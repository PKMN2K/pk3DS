using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace pk3DS.Core.Oras;

/// <summary>
/// A skeletal clip in BCH frame units. The player owns wrapping and timekeeping.
/// A missing scale, rotation or translation channel inherits its bind-pose value.
/// </summary>
public sealed partial class OrasMotion
{
    public delegate void Sampler(int track, float frame, ref Vector3 scale, ref Quaternion rotation, ref Vector3 translation);

    public string Name { get; }
    public float Frames { get; }
    public bool Loop { get; }
    public string[] Bones { get; }

    private readonly Sampler sampler;
    private readonly Track[] tracks;

    public OrasMotion(string name, float frames, bool loop, string[] bones, Sampler sample)
    {
        ArgumentNullException.ThrowIfNull(bones);
        ArgumentNullException.ThrowIfNull(sample);
        if (!float.IsFinite(frames) || frames < 0)
            throw new ArgumentOutOfRangeException(nameof(frames));
        Name = name ?? "";
        Frames = frames;
        Loop = loop;
        Bones = bones;
        sampler = sample;
    }

    private OrasMotion(string name, float frames, bool loop, string[] bones, Track[] tracks)
    {
        Name = name;
        Frames = frames;
        Loop = loop;
        Bones = bones;
        this.tracks = tracks;
    }

    /// <summary>Read skeletal clips from one uncompressed ORAS BCH section, leaving the source untouched.</summary>
    public static OrasMotion[] Decode(byte[] bch) => new MotionReader(bch).Read();

    public void Sample(int track, float frame, ref Vector3 scale, ref Quaternion rotation, ref Vector3 translation)
    {
        var euler = tracks?[track].Curves == null ? default : Euler(rotation);
        Sample(track, frame, ref scale, ref rotation, ref translation, euler);
    }

    // The rig has the original XYZ angles. Using those directly avoids ambiguity at gimbal lock.
    internal void Sample(int track, float frame, ref Vector3 scale, ref Quaternion rotation, ref Vector3 translation, Vector3 initialEuler)
    {
        if (sampler != null)
        {
            sampler(track, frame, ref scale, ref rotation, ref translation);
            return;
        }

        Track bone = tracks[track];
        if (bone.Curves is { } curves)
        {
            for (int i = 0; i < 3; i++)
            {
                if (curves[i] != null) scale[i] = curves[i].At(frame);
                if (curves[3 + i] != null) initialEuler[i] = curves[3 + i].At(frame);
                if (curves[6 + i] != null) translation[i] = curves[6 + i].At(frame);
            }
            if (curves[3] != null || curves[4] != null || curves[5] != null)
            {
                rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, initialEuler.Z)
                    * Quaternion.CreateFromAxisAngle(Vector3.UnitY, initialEuler.Y)
                    * Quaternion.CreateFromAxisAngle(Vector3.UnitX, initialEuler.X);
            }
        }
        else
        {
            if (bone.Scales != null) scale = bone.Scales.At(frame);
            if (bone.Rotations != null) rotation = bone.Rotations.At(frame);
            if (bone.Translations != null) translation = bone.Translations.At(frame);
        }
    }

    /// <summary>Baked matrices are model-space poses. Do not apply the parent transform again.</summary>
    public bool TrySampleWorld(int track, float frame, out Matrix4x4 world)
    {
        world = default;
        if (tracks?[track].World is not { } matrices)
            return false;
        world = matrices[Math.Clamp((int)(frame - tracks[track].Start), 0, matrices.Length - 1)];
        return true;
    }

    private static Vector3 Euler(Quaternion q)
    {
        var m = Matrix4x4.CreateFromQuaternion(q);
        float y = MathF.Asin(Math.Clamp(-m.M13, -1f, 1f));
        return MathF.Abs(m.M13) < .999999f
            ? new(MathF.Atan2(m.M23, m.M33), y, MathF.Atan2(m.M12, m.M11))
            : new(MathF.Atan2(-m.M32, m.M22), y, 0);
    }

    private sealed class Track
    {
        public Curve[] Curves;
        public Samples<Vector3> Scales, Translations;
        public Samples<Quaternion> Rotations;
        public Matrix4x4[] World;
        public float Start;
    }

    private sealed class Samples<T>(float start, T[] values, Func<T, T, float, T> interpolate)
    {
        public T At(float frame)
        {
            float t = Math.Clamp(frame - start, 0, values.Length - 1);
            int i = (int)t;
            return t == i ? values[i] : interpolate(values[i], values[i + 1], t - i);
        }
    }

    private readonly record struct Key(float Time, float Value, float In = 0, float Out = 0);

    private sealed class Curve(int mode, Key[] keys)
    {
        public float At(float frame)
        {
            if (frame <= keys[0].Time || keys.Length == 1) return keys[0].Value;
            if (frame >= keys[^1].Time) return keys[^1].Value;

            int lo = 0, hi = keys.Length - 1;
            while (hi - lo > 1)
            {
                int mid = (hi + lo) / 2;
                if (keys[mid].Time <= frame) lo = mid;
                else hi = mid;
            }
            Key a = keys[lo], b = keys[hi];
            if (mode == 0) return a.Value;
            float duration = b.Time - a.Time;
            float t = (frame - a.Time) / duration;
            if (mode == 1) return float.Lerp(a.Value, b.Value, t);
            // Cubic Hermite derivatives in BCH are measured per frame.
            float u = 1 - t;
            return float.Lerp(a.Value, b.Value, t * t * (3 - 2 * t))
                + duration * t * u * (u * a.Out - t * b.In);
        }
    }

    // Layout references: Ohana3DS Rebirth BCH and SPICA H3D animation records.
    // All record and data pointers here are relative to the content section.
    private sealed class MotionReader
    {
        private readonly byte[] data;
        private readonly int main, mainSize, strings, stringSize;
        private int tracksLeft = 32768, keysLeft = 1_000_000;

        public MotionReader(byte[] bch)
        {
            if (bch is not { Length: >= 0x44 and <= 0x8000000 } ||
                !bch.AsSpan(0, 4).SequenceEqual("BCH\0"u8) || bch[4] != 0x21)
                throw new InvalidDataException("Expected an ORAS animation BCH (compatibility 0x21).");
            data = bch;
            (main, mainSize) = Section(0);
            (strings, stringSize) = Section(1);
            if (mainSize < 15 * 12)
                throw new InvalidDataException("Incomplete BCH animation directory.");
        }

        private (int, int) Section(int index)
        {
            uint start = U32(8 + index * 4), size = U32(32 + index * 4);
            if (size > data.Length || (size != 0 && (start < 0x44 || start > data.Length - size)))
                throw new InvalidDataException("Invalid BCH animation section.");
            return ((int)start, (int)size);
        }

        private uint U32(int p) => ReadUInt32LittleEndian(data.AsSpan(p));
        private int U16(int p) => ReadUInt16LittleEndian(data.AsSpan(p));
        private float F32(int p) => Finite(ReadSingleLittleEndian(data.AsSpan(p)));
        private static float Finite(float value) => float.IsFinite(value)
            ? value : throw new InvalidDataException("Non-finite animation value.");

        private int Pointer(int p, int size)
        {
            uint offset = U32(p);
            if (offset < 15 * 12 || offset > mainSize || size > mainSize - (int)offset)
                throw new InvalidDataException("Animation data exceeds the BCH content section.");
            return main + (int)offset;
        }

        private string NameAt(int p)
        {
            uint offset = U32(p);
            if (offset >= stringSize)
                throw new InvalidDataException("Animation name outside the BCH strings.");
            int start = strings + (int)offset;
            int end = Array.IndexOf(data, (byte)0, start, Math.Min(512, stringSize - (int)offset));
            if (end < 0)
                throw new InvalidDataException("Unterminated animation name.");
            return Encoding.UTF8.GetString(data, start, end - start);
        }

        public OrasMotion[] Read()
        {
            uint count = U32(main + 0x64);
            if (count == 0) return [];
            if (count > 1024) throw new InvalidDataException("Too many skeletal animations.");
            int table = Pointer(main + 0x60, (int)count * 4);
            var result = new OrasMotion[count];
            for (int i = 0; i < result.Length; i++)
            {
                int p = Pointer(table + 4 * i, 24);
                float frames = F32(p + 8);
                uint n = U32(p + 16);
                if (frames is < 0 or > 1_000_000 || n > 1024 || n > tracksLeft)
                    throw new InvalidDataException("Invalid skeletal animation length or bone count.");
                tracksLeft -= (int)n;
                int elements = n == 0 ? 0 : Pointer(p + 12, 4 * (int)n);
                var names = new string[n];
                var decoded = new Track[n];
                for (int j = 0; j < decoded.Length; j++)
                {
                    int element = Pointer(elements + j * 4, 8);
                    names[j] = NameAt(element);
                    int type = U16(element + 6);
                    int bytes = type switch
                    {
                        4 => 48, 7 => 24, 9 => 28,
                        _ => throw new InvalidDataException($"Unsupported skeletal track type {type}."),
                    };
                    Pointer(elements + j * 4, bytes);
                    decoded[j] = type == 4 ? ReadTransform(element) :
                        type == 7 ? ReadQuaternionTrack(element) : ReadWorld(element);
                }
                result[i] = new OrasMotion(NameAt(p), frames, (data[p + 4] & 1) != 0, names, decoded);
            }
            // A bad optional visibility table must not discard usable skeletal motion.
            try { AttachVisibility(result); }
            catch (InvalidDataException) { }
            return result;
        }

        private void AttachVisibility(OrasMotion[] clips)
        {
            uint count = U32(main + 0x7C);
            if (count is 0 or > 1024) return;
            int table = Pointer(main + 0x78, (int)count * 4);
            var named = new Dictionary<string, OrasMotion>(StringComparer.Ordinal);
            foreach (var clip in clips)
                named.TryAdd(clip.Name, clip);
            int bytesLeft = 4 * 1024 * 1024;
            for (int i = 0; i < count; i++)
            {
                int clip = Pointer(table + i * 4, 24);
                if (!named.TryGetValue(NameAt(clip), out var motion)) continue;
                uint n = U32(clip + 16);
                if (n == 0 || n > 1024 || n > tracksLeft) continue;
                tracksLeft -= (int)n;
                int elements = Pointer(clip + 12, (int)n * 4);
                int samples = -1;
                for (int j = 0; j < n; j++)
                {
                    int element = Pointer(elements + j * 4, 28);
                    // Boolean mesh node channel, sampled once per frame from time zero.
                    if (U16(element + 4) != 49 || U16(element + 6) != 8 || F32(element + 8) != 0)
                        continue;
                    uint length = U32(element + 24);
                    if (length is 0 or > 1_000_001 || (samples >= 0 && length != samples)) continue;
                    int bytes = ((int)length + 7) / 8;
                    if (bytes > bytesLeft) return;
                    bytesLeft -= bytes;
                    int bits = Pointer(element + 20, bytes);
                    if (samples < 0)
                    {
                        samples = (int)length;
                        motion.Visibility = new OrasVisibility(samples - 1);
                    }
                    motion.Visibility.Add(NameAt(element), data.AsSpan(bits, bytes));
                }
            }
        }

        private Track ReadTransform(int p)
        {
            uint flags = U32(p + 8);
            var curves = new Curve[9];
            for (int i = 0; i < curves.Length; i++)
            {
                if ((flags & (1u << (16 + i))) != 0) continue;
                int address = p + 12 + 4 * i;
                int constant = i < 6 ? i + 6 : i + 7; // Skip reserved rotation W.
                curves[i] = (flags & (1u << constant)) == 0
                    ? ReadCurve(Pointer(address, 36))
                    : new Curve(0, [new Key(0, F32(address))]);
            }
            return new Track { Curves = curves };
        }

        private int DataBlock(int p, uint count, int stride)
        {
            if (count == 0 || count > keysLeft)
                throw new InvalidDataException("Invalid animation key count.");
            keysLeft -= (int)count;
            return Pointer(p, stride * (int)count);
        }

        private Curve ReadCurve(int p)
        {
            ReadOnlySpan<byte> strides = [16, 8, 6, 12, 6, 4, 8, 4];
            int mode = data[p + 12], format = data[p + 13], count = U16(p + 14);
            if (format >= strides.Length || mode > 2)
                throw new InvalidDataException("Unsupported BCH curve encoding.");
            float scale = F32(p + 16), offset = F32(p + 20), timeScale = F32(p + 24);
            int q = DataBlock(p + 32, (uint)count, strides[format]);
            var keys = new Key[count];
            for (int i = 0; i < count; i++, q += strides[format])
            {
                // Full or packed Hermite, shared tangent Hermite, then step/linear.
                uint bits = U32(q);
                Key raw = format switch
                {
                    0 => new(F32(q), F32(q + 4), F32(q + 8), F32(q + 12)),
                    1 => new(bits & 4095, bits >> 12, (short)U16(q + 4) / 256f, (short)U16(q + 6) / 256f),
                    2 => new(data[q], U16(q + 1), Signed12(U16(q + 3)), Signed12(U16(q + 4) >> 4)),
                    3 => new(F32(q), F32(q + 4), F32(q + 8), F32(q + 8)),
                    4 => new(U16(q) / 32f, U16(q + 2), (short)U16(q + 4) / 256f, (short)U16(q + 4) / 256f),
                    5 => new(data[q], (bits >> 8) & 4095, Signed12((int)(bits >> 20)), Signed12((int)(bits >> 20))),
                    6 => new(F32(q), F32(q + 4)),
                    _ => new(bits & 4095, bits >> 12),
                };
                keys[i] = raw with { Time = Finite(raw.Time * timeScale), Value = Finite(raw.Value * scale + offset) };
                if (i > 0 && keys[i].Time < keys[i - 1].Time)
                    throw new InvalidDataException("Unordered BCH animation keys.");
            }
            return new Curve(mode, keys);

            static float Signed12(int v) => ((v << 20) >> 20) / 32f;
        }

        private Track ReadQuaternionTrack(int p)
        {
            uint flags = U32(p + 8);
            var track = new Track();
            for (int i = 0; i < 3; i++)
            {
                if ((flags & (32u >> i)) != 0) continue;
                int stride = i == 1 ? 16 : 12;
                bool constant = (flags & (4u >> i)) != 0;
                int entry = p + 12 + 4 * i;
                int header = constant ? 0 : Pointer(entry, 20);
                float start = constant ? 0 : F32(header);
                uint count = constant ? 1 : U32(header + 16);
                int q = DataBlock(constant ? entry : header + 12, count, stride);
                if (i == 1)
                {
                    var keys = new Quaternion[count];
                    for (int j = 0; j < count; j++, q += 16)
                    {
                        var value = new Quaternion(F32(q), F32(q + 4), F32(q + 8), F32(q + 12));
                        if (value.LengthSquared() < 1e-12f || !float.IsFinite(value.LengthSquared()))
                            throw new InvalidDataException("Invalid BCH rotation quaternion.");
                        keys[j] = Quaternion.Normalize(value);
                    }
                    track.Rotations = new(start, keys, Quaternion.Slerp);
                }
                else
                {
                    var keys = new Vector3[count];
                    for (int j = 0; j < count; j++, q += 12)
                        keys[j] = new(F32(q), F32(q + 4), F32(q + 8));
                    var samples = new Samples<Vector3>(start, keys, Vector3.Lerp);
                    if (i == 0) track.Scales = samples;
                    else track.Translations = samples;
                }
            }
            return track;
        }

        private Track ReadWorld(int p)
        {
            uint count = U32(p + 24);
            int q = DataBlock(p + 20, count, 48);
            var matrices = new Matrix4x4[count];
            for (int i = 0; i < count; i++, q += 48)
            {
                matrices[i] = new Matrix4x4(
                    F32(q), F32(q + 16), F32(q + 32), 0,
                    F32(q + 4), F32(q + 20), F32(q + 36), 0,
                    F32(q + 8), F32(q + 24), F32(q + 40), 0,
                    F32(q + 12), F32(q + 28), F32(q + 44), 1);
            }
            return new Track { World = matrices, Start = F32(p + 8) };
        }
    }
}
