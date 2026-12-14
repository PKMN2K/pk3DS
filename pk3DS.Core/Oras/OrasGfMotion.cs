using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace pk3DS.Core.Oras;

/// <summary>
/// Game Freak skeletal playback for Gen VI packs and compatible Gen VII clips.
/// Format references: SPICA GFL/GFL2 motion and Ohana3DS Rebirth GfMotion.
/// No conversion to game data is performed.
/// </summary>
public static class OrasGfMotion
{
    private const uint Gf2Magic = 0x00060000;
    private const int MaxEntries = 1024;

    /// <summary>Reads raw motion data or the original two-letter package, including non-BCH entries.</summary>
    public static OrasMotion[] Decode(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length > 64 * 1024 * 1024)
            throw new InvalidDataException("Motion package exceeds the preview size limit.");
        ReadOnlySpan<byte> source = data;
        var clips = new List<OrasMotion>();
        var budget = new Budget();
        if (source.StartsWith("PC"u8) || source.StartsWith("PB"u8) ||
            source.StartsWith("PK"u8) || source.StartsWith("BS"u8))
        {
            var table = new Input(source[2..]);
            int count = table.U16();
            if (count > MaxEntries)
                throw new InvalidDataException("Too many motion package entries.");
            int start = table.Length(data.Length);
            if (start < 8 + 4 * count)
                throw new InvalidDataException("Invalid motion package header.");
            for (int i = 0; i < count; i++)
            {
                int end = table.Length(data.Length);
                if (end < start)
                    throw new InvalidDataException("Overlapping motion package entries.");
                ReadEntry(source[start..end], i, clips, budget);
                start = end;
            }
        }
        else
            ReadEntry(source, 0, clips, budget);
        return clips.ToArray();
    }

    private static void ReadEntry(ReadOnlySpan<byte> source, int slot, List<OrasMotion> clips, Budget budget)
    {
        if (source.Length < 4) return;
        uint magic = ReadUInt32LittleEndian(source);
        if (magic == Gf2Magic)
        {
            ReadGf2(source, slot, clips, budget);
            return;
        }
        // Neither generation puts a magic word on the inner offset table. In GF2
        // offsets are relative to byte 4, whereas GF1 begins with a shared rig.
        if (magic is 0 or > MaxEntries || source.Length < 4 + magic * 4)
            return;
        int count = (int)magic;
        int first = 0;
        for (int i = 0; i < count && first == 0; i++)
            first = ReadInt32LittleEndian(source[(4 + i * 4)..]);
        if (first < count * 4 || first > source.Length - 4)
            return;
        bool gf2 = first <= source.Length - 8 && ReadUInt32LittleEndian(source[(first + 4)..]) == Gf2Magic;
        if (!gf2 && (first < count * 4 + 4 || count < 2 ||
            ReadInt32LittleEndian(source[4..]) == 0 || source[first] == 0))
            return;
        var parts = new List<(int Offset, int Slot)>();
        for (int i = 0; i < count; i++)
        {
            int address = ReadInt32LittleEndian(source[(4 + i * 4)..]);
            if (address == 0) continue;
            if (address < count * 4 + (gf2 ? 0 : 4) || address > source.Length - (gf2 ? 12 : 4))
                throw new InvalidDataException("Invalid motion pack pointer.");
            parts.Add((address + (gf2 ? 4 : 0), i));
        }
        parts.Sort();
        if (!gf2 && parts[0].Slot != 0)
            throw new InvalidDataException("Missing motion skeleton.");
        Rig rig = default;
        for (int i = 0; i < parts.Count; i++)
        {
            var (offset, index) = parts[i];
            int end = i + 1 < parts.Count ? parts[i + 1].Offset : source.Length;
            if (offset == end)
                continue;
            var part = source[offset..end];
            if (gf2)
            {
                if (part.Length >= 4 && ReadUInt32LittleEndian(part) == Gf2Magic)
                    ReadGf2(part, index, clips, budget);
            }
            else if (index == 0)
                rig = ReadRig(part);
            else
                ReadGf1(part, index - 1, rig, clips, budget);
        }
    }

    // Bound retained objects across the entire package, even for many sparse clips.
    private sealed class Budget
    {
        private int tracks = 32768, keys = 1_000_000, motions = 512;
        public void Clip(int count)
        {
            if (--motions < 0 || (tracks -= count) < 0)
                throw new InvalidDataException("Too many skeletal tracks to preview.");
        }

        public void Keys(int count)
        {
            if ((keys -= count) < 0)
                throw new InvalidDataException("Too many animation keys to preview.");
        }
    }

    private ref struct Input(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> source = bytes;
        private int position;

        public ReadOnlySpan<byte> Take(int size)
        {
            if (size < 0 || size > source.Length - position)
                throw new InvalidDataException("Truncated motion data.");
            int start = position;
            position += size;
            return source.Slice(start, size);
        }

        public byte U8() => Take(1)[0];
        public ushort U16() => ReadUInt16LittleEndian(Take(2));
        public uint U32() => ReadUInt32LittleEndian(Take(4));
        public int Frame(int last) => last > 255 ? U16() : U8();
        public void Align(int boundary) => Take(-position & (boundary - 1));

        public int Length(int max)
        {
            uint n = U32();
            if (n > max)
                throw new InvalidDataException("Invalid motion length or count.");
            return (int)n;
        }

        public float Float() => Finite(ReadSingleLittleEndian(Take(4)));

        public string Name(bool terminated)
        {
            int n = terminated ? source[position..].IndexOf((byte)0) : U8();
            if (n is <= 0 or > 255)
                throw new InvalidDataException("Invalid motion bone name.");
            string name = Encoding.UTF8.GetString(Take(n));
            if (terminated) U8();
            return name;
        }
    }

    private static float Finite(float value) => float.IsFinite(value) && Math.Abs(value) <= 1e12f
        ? value : throw new InvalidDataException("Invalid animation value.");

    private readonly record struct Rig(string[] Names, bool[] World);

    private static Rig ReadRig(ReadOnlySpan<byte> data)
    {
        var input = new Input(data);
        int count = input.U8();
        if (count == 0) throw new InvalidDataException("Empty GF1 rig.");
        input.U8(); // index of first skeleton bone
        var names = new string[count];
        var world = new bool[count];
        names[0] = "Origin";
        for (int i = 1; i < count; i++)
        {
            input.U8(); // parent index, taken from the preview model
            world[i] = (input.U8() & 8) != 0;
            input.U8(); // child count
        }
        for (int i = 1; i < count; i++)
            names[i] = input.Name(true);
        input.Align(4);
        input.Take(count * 28); // use the preview model's bind pose
        return new Rig(names, world);
    }

    private static void ReadGf1(ReadOnlySpan<byte> source, int slot, Rig rig, List<OrasMotion> clips, Budget budget)
    {
        var input = new Input(source);
        int count = input.U16();
        int last = input.U16();
        if (last == 0 || count <= 2) return;
        if (rig.Names == null || count > 2 + 9 * rig.Names.Length)
            throw new InvalidDataException("Invalid GF1 motion track count.");
        budget.Clip(rig.Names.Length);

        // Groups of eight packed 3-bit codes precede a separate time table.
        // The two leading codes are reserved. A code of 1 skips a whole vector.
        var codes = new int[count];
        int word = 0;
        for (int i = 0; i < count; i++)
        {
            if (i % 8 == 0)
                word = input.U16() | (input.U8() << 16);
            codes[i] = word & 7;
            word >>= 3;
        }
        if (last > 255) input.Align(2);
        var keys = new Queue<Key[]>();
        foreach (int code in codes)
        {
            if (code < 6) continue;
            int n = input.Frame(last) + 2; // implicit first and last keys
            if (n > last + 1) throw new InvalidDataException("Too many GF1 keys.");
            budget.Keys(n);
            var times = new Key[n];
            times[^1] = new Key(last, 0, 0);
            for (int j = 1; j < n - 1; j++)
            {
                int frame = input.Frame(last);
                if (frame <= times[j - 1].Frame || frame >= last)
                    throw new InvalidDataException("Invalid GF1 key times.");
                times[j] = new Key(frame, 0, 0);
            }
            keys.Enqueue(times);
        }
        input.Align(4);
        var names = new List<string>();
        var tracks = new List<Track>();
        var world = new List<bool>();
        int component = 0, previous = -1;
        for (int i = 2; i < count; i++)
        {
            int code = codes[i];
            if (code == 1)
            {
                component += 3;
                continue;
            }
            int bone = component / 9;
            if (bone >= rig.Names.Length) throw new InvalidDataException("GF1 motion exceeds rig size.");
            if (previous != bone)
            {
                names.Add(rig.Names[bone]);
                world.Add(rig.World[bone] && component % 9 < 3);
                tracks.Add(new Track());
                previous = bone;
            }
            // The older format orders components T/R/S instead of S/R/T.
            int index = component % 9;
            index = index < 3 ? index + 6 : index >= 6 ? index - 6 : index;
            tracks[^1].Channels[index] = code switch
            {
                0 => Constant(0),
                2 => Constant(MathF.PI / 2),
                3 => Constant(MathF.PI),
                4 => Constant(-MathF.PI / 2),
                5 => Constant(input.Float()),
                _ => ReadGf1Values(ref input, keys.Dequeue(), code == 6),
            };
            component++;
        }
        if (names.Count == 0) return;
        var clip = Motion($"GF1 motion {slot:D2}", last, false, names.ToArray(), tracks.ToArray());
        clip.WorldTranslations = world.ToArray();
        clips.Add(clip);
    }

    private static Curve ReadGf1Values(ref Input data, Key[] keys, bool linear)
    {
        for (int j = 0; j < keys.Length; j++)
        {
            float value = data.Float();
            // GF1 tangents are per second at 30 fps.
            float slope = linear ? 0 : data.Float() / 30;
            keys[j] = new Key(keys[j].Frame, value, slope);
        }
        return new Curve(keys, Linear: linear);
    }

    private static void ReadGf2(ReadOnlySpan<byte> source, int slot, List<OrasMotion> clips, Budget budget)
    {
        var input = new Input(source[4..]);
        int sections = input.Length(64);
        ReadOnlySpan<byte> header = default, skeleton = default, visibility = default;
        for (int i = 0; i < sections; i++)
        {
            uint kind = input.U32();
            int length = input.Length(source.Length);
            int start = input.Length(source.Length - length);
            if (start < 8 + sections * 12 && length != 0)
                throw new InvalidDataException("Invalid motion section offset.");
            if (kind == 0) header = source.Slice(start, length);
            if (kind == 1) skeleton = source.Slice(start, length);
            if (kind == 6) visibility = source.Slice(start, length);
        }
        if (skeleton.IsEmpty) return; // material, visibility or effect data only
        var info = new Input(header);
        int last = info.Length(65535);
        bool loop = (info.U16() & 1) != 0;
        var body = new Input(skeleton);
        int count = body.Length(512);
        if (count == 0 || last == 0) return;
        budget.Clip(count);
        var text = new Input(body.Take(body.Length(skeleton.Length)));
        var names = new string[count];
        var tracks = new Track[count];
        for (int i = 0; i < count; i++)
        {
            names[i] = text.Name(false);
            uint flags = body.U32();
            var track = tracks[i] = new Track { AxisAngle = (flags >> 31) == 0 };
            var values = new Input(body.Take(body.Length(skeleton.Length)));
            for (int axis = 0; axis < 9; axis++, flags >>= 3)
            {
                track.Channels[axis] = (flags & 7) switch
                {
                    0 => default, // bind component
                    1 => Constant(0),
                    2 => Constant(1),
                    3 => Constant(values.Float()),
                    4 => ReadCurve(ref values, last, true, budget),
                    5 => ReadCurve(ref values, last, false, budget),
                    _ => throw new InvalidDataException("Unknown motion curve encoding."),
                };
            }
        }
        var clip = Motion($"GF2 motion {slot:D2}", last, loop, names, tracks);
        if (!visibility.IsEmpty)
            clip.Visibility = OrasVisibility.Decode(visibility, last);
        clips.Add(clip);
    }

    private static Curve ReadCurve(ref Input data, int last, bool quantized, Budget budget)
    {
        int count = data.Length(last + 1);
        if (count == 0) throw new InvalidDataException("Missing motion keys.");
        budget.Keys(count);
        var keys = new Key[count];
        int previous = -1;
        for (int i = 0; i < count; i++)
        {
            int frame = data.Frame(last);
            if (frame <= previous || frame > last)
                throw new InvalidDataException("Invalid motion key times.");
            previous = frame;
            keys[i] = new Key(frame, 0, 0);
        }
        data.Align(4);
        float amplitude = 0, offset = 0, slopeRange = 0, slopeOffset = 0;
        if (quantized)
        {
            amplitude = data.Float();
            offset = data.Float();
            slopeRange = data.Float();
            slopeOffset = data.Float();
        }
        for (int i = 0; i < count; i++)
        {
            float value = quantized ? Finite(offset + data.U16() / 65535f * amplitude) : data.Float();
            float slope = quantized ? Finite(slopeOffset + data.U16() / 65535f * slopeRange) : data.Float();
            keys[i] = new Key(keys[i].Frame, value, slope);
        }
        return new Curve(keys);
    }

    private readonly record struct Key(int Frame, float Value, float Slope);
    private static Curve Constant(float value) => new(null, value);

    private readonly record struct Curve(Key[] Keys, float? Fixed = null, bool Linear = false)
    {
        public bool Present => Fixed.HasValue || Keys != null;
        public float Evaluate(float frame, float fallback)
        {
            if (Keys == null) return Fixed ?? fallback;
            if (frame <= Keys[0].Frame) return Keys[0].Value;
            if (frame >= Keys[^1].Frame) return Keys[^1].Value;
            int lo = 0, hi = Keys.Length - 1;
            while (hi > lo + 1)
            {
                int mid = (lo + hi) / 2;
                if (frame < Keys[mid].Frame) hi = mid;
                else lo = mid;
            }
            var a = Keys[lo];
            var b = Keys[hi];
            float duration = b.Frame - a.Frame;
            float t = (frame - a.Frame) / duration;
            if (Linear) return float.Lerp(a.Value, b.Value, t);
            float u = 1 - t;
            return (1 + 2 * t) * u * u * a.Value + (1 + 2 * u) * t * t * b.Value
                + duration * u * t * (u * a.Slope - t * b.Slope);
        }
    }

    private static OrasMotion Motion(string name, int last, bool loop, string[] bones, Track[] tracks) =>
        new(name, last, loop, bones,
            (int index, float frame, ref Vector3 scale, ref Quaternion rotation, ref Vector3 translation) =>
                tracks[index].Sample(frame, ref scale, ref rotation, ref translation));

    private sealed class Track
    {
        public readonly Curve[] Channels = new Curve[9]; // scale, rotation, translation
        public bool AxisAngle;

        private Vector3 Evaluate(int offset, float frame, Vector3 fallback) => new(
            Channels[offset].Evaluate(frame, fallback.X),
            Channels[offset + 1].Evaluate(frame, fallback.Y),
            Channels[offset + 2].Evaluate(frame, fallback.Z));

        public void Sample(float frame, ref Vector3 scale, ref Quaternion rotation, ref Vector3 translation)
        {
            scale = Evaluate(0, frame, scale);
            translation = Evaluate(6, frame, translation);
            if (!Channels[3].Present && !Channels[4].Present && !Channels[5].Present) return;
            bool full = Channels[3].Present && Channels[4].Present && Channels[5].Present;
            if (AxisAngle)
            {
                // GF2 stores the logarithm of a unit quaternion, a half-angle vector.
                Vector3 v = Evaluate(3, frame, full ? default : HalfAngle(rotation));
                float angle = v.Length();
                rotation = angle < 1e-8f ? Quaternion.Identity :
                    Quaternion.CreateFromAxisAngle(v / angle, 2 * angle);
                return;
            }
            Vector3 euler = Evaluate(3, frame, full ? default : ToEuler(rotation));
            rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, euler.Z)
                     * Quaternion.CreateFromAxisAngle(Vector3.UnitY, euler.Y)
                     * Quaternion.CreateFromAxisAngle(Vector3.UnitX, euler.X);
        }

        private static Vector3 HalfAngle(Quaternion q)
        {
            if (q.W < 0) q = -q;
            Vector3 axis = new(q.X, q.Y, q.Z);
            float length = axis.Length();
            return length < 1e-8f ? default : axis * (MathF.Atan2(length, q.W) / length);
        }

        private static Vector3 ToEuler(Quaternion q)
        {
            var m = Matrix4x4.CreateFromQuaternion(q);
            return new Vector3(MathF.Atan2(m.M23, m.M33), MathF.Asin(Math.Clamp(-m.M13, -1, 1)),
                MathF.Atan2(m.M12, m.M11));
        }
    }
}

public sealed partial class OrasMotion
{
    /// <summary>Optional GF1 world-space translation flags, indexed by motion track.</summary>
    public bool[] WorldTranslations { get; internal set; }
}
