using System;
using System.Collections.Generic;
using System.IO;
using pk3DS.Core.CTR;
using static System.Buffers.Binary.BinaryPrimitives;

namespace pk3DS.Core.Oras;

/// <summary>
/// Bridges ORAS BinLinker archives to the single PC file opened by Ohana3DS Rebirth.
/// Preview files are disposable. Apply edits to the original member with Replace.
/// </summary>
public static class OhanaPackage
{
    // Bound both nested containers and cumulative LZ11 expansion for a single request.
    private const int MaxBytes = 128 * 1024 * 1024;
    private const int MaxDepth = 8;

    /// <summary>Combine a model, one texture variant and optional animations into a flat PC.</summary>
    public static byte[] Preview(params byte[][] members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var reader = new Reader();
        foreach (var member in members)
            reader.Read(member);
        if (reader.Sections.Count == 0)
            throw new InvalidDataException("No BCH files were found for the preview.");
        return Mini.PackMini(reader.Sections.ToArray(), "PC");
    }

    /// <summary>Extract raw BCH resources in archive order, omitting empty slots and auxiliary data.</summary>
    public static byte[][] Unpack(byte[] member)
    {
        var reader = new Reader();
        reader.Read(member);
        return reader.Sections.ToArray();
    }

    /// <summary>Replace one zero-based Unpack result. Only its enclosing wrappers are rewritten.</summary>
    public static byte[] Replace(byte[] original, int section, byte[] bch)
    {
        ArgumentNullException.ThrowIfNull(bch);
        ArgumentOutOfRangeException.ThrowIfNegative(section);
        int classes = ValidateBch(bch);
        var reader = new Reader(section, bch, classes);
        var updated = reader.Read(original);
        if (section >= reader.Sections.Count)
            throw new ArgumentOutOfRangeException(nameof(section), "BCH section does not exist in this member.");
        return updated ?? (byte[])original.Clone();
    }

    private sealed class Reader(int target = -1, byte[] replacement = null, int replacementClasses = 0)
    {
        public readonly List<byte[]> Sections = [];
        private int remaining = MaxBytes;

        public byte[] Read(byte[] member)
        {
            ArgumentNullException.ThrowIfNull(member);
            Reserve(member.Length);
            return Visit(member, 0);
        }

        private void Reserve(int size)
        {
            if (size < 0 || size > remaining)
                throw new InvalidDataException("Model package exceeds the 128 MiB expansion limit.");
            remaining -= size;
        }

        // A null return means no change at this level. Traverse all children even after
        // matching the target so a corrupt trailing section cannot be silently retained.
        private byte[] Visit(ReadOnlySpan<byte> input, int depth)
        {
            if (depth > MaxDepth)
                throw new InvalidDataException("Model package nesting is too deep.");
            if (input.StartsWith("BCH"u8))
            {
                int classes = ValidateBch(input);
                if (Sections.Count == ushort.MaxValue)
                    throw new InvalidDataException("Too many BCH files for one PC package.");
                Sections.Add(input.ToArray());
                if (Sections.Count - 1 != target || input.SequenceEqual(replacement))
                    return null;
                if (input[4] != replacement[4])
                    throw new InvalidDataException("The replacement uses a different BCH compatibility version.");
                if (classes != replacementClasses)
                    throw new InvalidDataException("The replacement must contain the same kinds of models, textures and animations as the original BCH.");
                return (byte[])replacement.Clone();
            }

            if (input.Length > 0 && input[0] == 0x11)
                return VisitCompressed(input, depth);

            if (input.Length >= 2 && input[0] is >= (byte)'A' and <= (byte)'Z' && input[1] is >= (byte)'A' and <= (byte)'Z')
                return VisitArchive(input, depth);

            // Some Pokémon containers have non-BCH metadata interleaved with resources.
            if (depth == 0)
                throw new InvalidDataException("Expected a BCH file or a Pokémon model container.");
            return null;
        }

        private byte[] VisitArchive(ReadOnlySpan<byte> input, int depth)
        {
            if (input.Length < 8)
                throw new InvalidDataException("Incomplete Pokémon container header.");
            int count = ReadUInt16LittleEndian(input[2..]);
            int tableEnd = 8 + (4 * count);
            if (tableEnd > input.Length)
                throw new InvalidDataException("Incomplete Pokémon container offset table.");

            int start = ReadInt32LittleEndian(input[4..]);
            if (start < tableEnd || start > input.Length)
                throw new InvalidDataException("Invalid Pokémon container data offset.");
            byte[] result = null;
            for (int i = 0; i < count; i++)
            {
                int end = ReadInt32LittleEndian(input[(8 + 4 * i)..]);
                if (end < start || end > input.Length)
                    throw new InvalidDataException($"Invalid bounds for container item {i}.");
                var edited = Visit(input[start..end], depth + 1);
                if (edited != null)
                {
                    // Retain header extensions, skipped slots, sibling bytes and any trailer.
                    int length = edited.Length;
                    if (((start | end) & 3) == 0)
                        length = (length + 3) & ~3;
                    int delta = length - (end - start);
                    result = new byte[input.Length + delta];
                    input[..start].CopyTo(result);
                    edited.CopyTo(result, start);
                    input[end..].CopyTo(result.AsSpan(end + delta));
                    for (int offset = 8 + (4 * i); offset < tableEnd; offset += 4)
                        WriteInt32LittleEndian(result.AsSpan(offset), ReadInt32LittleEndian(input[offset..]) + delta);
                }
                start = end;
            }
            return result;
        }

        private byte[] VisitCompressed(ReadOnlySpan<byte> input, int depth)
        {
            if (input.Length < 4)
                throw new InvalidDataException("Truncated LZ11 header.");
            int size = (int)(ReadUInt32LittleEndian(input) >> 8);
            if (size == 0)
            {
                if (input.Length < 8)
                    throw new InvalidDataException("Truncated extended LZ11 header.");
                size = ReadInt32LittleEndian(input[4..]);
            }
            Reserve(size);
            using var source = new MemoryStream(input.ToArray(), false);
            using var plain = new MemoryStream();
            try
            {
                LZSS.Decompress(source, source.Length, plain);
            }
            catch (TooMuchInputException ex)
            {
                // Some containers align compressed contents more strictly than LZ11's four bytes.
                if (input[(int)ex.ReadBytes..].ContainsAnyExcept((byte)0, (byte)0xFF))
                    throw new InvalidDataException("Unexpected data after an LZ11 stream.", ex);
            }
            catch (IOException ex)
            {
                throw new InvalidDataException("Truncated LZ11 model data.", ex);
            }
            if (plain.Length != size)
                throw new InvalidDataException("LZ11 model size does not match the header.");

            var edited = Visit(plain.GetBuffer().AsSpan(0, size), depth + 1);
            if (edited == null)
                return null;
            if (edited.Length > 0xFFFFFF)
                throw new InvalidDataException("The edited model exceeds the pk3DS LZ11 compressor limit.");
            using var data = new MemoryStream(edited, false);
            using var encoded = new MemoryStream();
            LZSS.Compress(data, edited.Length, encoded, true);
            return encoded.ToArray();
        }
    }

    // Validate the BCH envelope independently of the viewer. Offsets here are file
    // offsets, unlike the relative pointers inside each content table.
    private static int ValidateBch(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || data.Length > MaxBytes || !data.StartsWith("BCH\0"u8))
            throw new InvalidDataException("Expected an uncompressed BCH file.");
        int count = data[4] > 0x20 ? 6 : 5;
        int sizes = 8 + (4 * count);
        int header = sizes + (4 * count) + (data[4] > 7 ? 12 : 8);
        const int directorySize = 15 * 12;
        if (data.Length < header || ReadUInt32LittleEndian(data[sizes..]) < directorySize)
            throw new InvalidDataException("Incomplete BCH header or content directory.");
        for (int i = 0; i < count; i++)
        {
            uint start = ReadUInt32LittleEndian(data[(8 + 4 * i)..]);
            uint length = ReadUInt32LittleEndian(data[(sizes + 4 * i)..]);
            if (length != 0 && (start < header || start > data.Length || length > data.Length - start))
                throw new InvalidDataException($"BCH data block {i} lies outside the file.");
        }

        // The main directory holds triples of pointer-table offset, count, name-tree
        // offset. Compare resource classes, not exact asset counts or optional materials.
        var main = data.Slice(ReadInt32LittleEndian(data[8..]), ReadInt32LittleEndian(data[sizes..]));
        int classes = 0;
        for (int i = 0; i < 15; i++)
        {
            int offset = ReadInt32LittleEndian(main[(12 * i)..]);
            int entries = ReadInt32LittleEndian(main[(12 * i + 4)..]);
            if (entries == 0)
                continue;
            if (offset < directorySize || offset > main.Length || entries < 0 || entries > (main.Length - offset) / 4)
                throw new InvalidDataException($"Invalid BCH pointer table {i}.");
            for (int j = 0; j < entries; j++)
            {
                int pointer = ReadInt32LittleEndian(main[(offset + 4 * j)..]);
                if (pointer < directorySize || pointer >= main.Length)
                    throw new InvalidDataException($"Invalid BCH resource pointer in table {i}.");
            }
            if (i is 0 or 3 or (>= 8 and <= 13))
                classes |= 1 << i;
        }
        return classes;
    }
}
