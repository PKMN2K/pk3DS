using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace pk3DS.Core.Oras;

public sealed partial class OrasMotion
{
    internal OrasVisibility Visibility { get; set; }

    /// <summary>Returns the mesh node's visibility, or null if the clip leaves it to the model.</summary>
    public bool? IsVisible(string node, float frame) => Visibility?.IsVisible(node, frame);
}

/// <summary>Packed mesh visibility. The last frame has its own visibility sample.</summary>
internal sealed class OrasVisibility
{
    private readonly Dictionary<string, byte[]> tracks = new(StringComparer.Ordinal);
    private readonly int last;

    internal OrasVisibility(int lastFrame)
    {
        if (lastFrame is < 0 or > 1_000_000)
            throw new InvalidDataException("Invalid visibility duration.");
        last = lastFrame;
    }

    internal void Add(string name, ReadOnlySpan<byte> bits)
    {
        int stride = (last >> 3) + 1;
        if (bits.Length < stride)
            throw new InvalidDataException("Truncated visibility track.");
        tracks[name] = bits[..stride].ToArray();
    }

    /// <summary>Decode Game Freak motion section 6.</summary>
    public static OrasVisibility Decode(ReadOnlySpan<byte> section, int lastFrame)
    {
        if (section.Length < 8)
            throw new InvalidDataException("Invalid visibility section.");

        var result = new OrasVisibility(lastFrame);
        int count = ReadInt32LittleEndian(section);
        int nameBytes = ReadInt32LittleEndian(section[4..]);
        int stride = (lastFrame >> 3) + 1;
        if (count is < 0 or > 4096 || nameBytes < count || nameBytes > section.Length - 8 ||
            count > (section.Length - 8 - nameBytes) / stride)
            throw new InvalidDataException("Invalid visibility track table.");

        // Names are length-prefixed. Their shared block can have trailing padding.
        // Each track starts on a byte boundary and is packed low bit first.
        var names = section.Slice(8, nameBytes);
        var samples = section[(8 + nameBytes)..];
        for (int i = 0; i < count; i++)
        {
            if (names.IsEmpty || names[0] >= names.Length)
                throw new InvalidDataException("Truncated visibility node name.");
            int length = names[0];
            string name = Encoding.UTF8.GetString(names.Slice(1, length));
            names = names[(1 + length)..];
            result.Add(name, samples.Slice(i * stride, stride));
        }
        return result;
    }

    public bool? IsVisible(string node, float frame)
    {
        if (string.IsNullOrEmpty(node) || !float.IsFinite(frame) || !tracks.TryGetValue(node, out var bits))
            return null;
        int index = (int)Math.Clamp(frame, 0, last);
        return (bits[index >> 3] & (1 << (index & 7))) != 0;
    }
}
