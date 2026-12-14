using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32.SafeHandles;
using pk3DS.Core.CTR;
using static System.Buffers.Binary.BinaryPrimitives;

namespace pk3DS.Core.Oras;

/// <summary>
/// Random access to the flat model GARC in OR/AS RomFS a/0/0/8. Keep its directory
/// and model index in memory, never the entire archive. The source is read-only.
/// </summary>
public sealed class OrasArchive : IDisposable
{
    private readonly SafeFileHandle source;
    private readonly byte[] directory;
    private readonly byte[] models;
    private readonly int alignment;
    private readonly int entries;
    private readonly int dataLength;
    private const int MaxMember = 64 * 1024 * 1024;

    public int FileCount { get; }
    public int SpeciesLimit => Math.Min(721, models.Length / 4);

    public OrasArchive(string path)
    {
        source = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            Span<byte> header = stackalloc byte[0x1C];
            ReadAt(0, header);
            var fato = Int(header, 4);
            var version = ReadUInt16LittleEndian(header[10..]);
            if (!header.StartsWith("CRAG"u8) || ReadUInt16LittleEndian(header[8..]) != 0xFEFF ||
                Int(header, 12) != 4 || (version, fato) is not ((0x400, 0x1C) or (0x600, 0x24)))
                throw new InvalidDataException("Expected a little-endian GARC v4 or v6.");

            var size = Int(header, 0x14);
            var start = Int(header, 0x10);
            // In a flat GARC each entry contributes a FATO offset and a single FATB record.
            if (size != RandomAccess.GetLength(source) || start < fato + 36 ||
                start > size || start > fato + 36 + 20 * ushort.MaxValue)
                throw new InvalidDataException("Invalid GARC length or data offset.");

            directory = new byte[start];
            ReadAt(0, directory);
            dataLength = size - start;
            alignment = version == 0x400 ? 4 : Int(directory, 0x20);
            if (alignment is < 1 or > 4096 || (alignment & (alignment - 1)) != 0)
                throw new InvalidDataException("Invalid GARC alignment.");

            FileCount = ReadUInt16LittleEndian(directory.AsSpan(fato + 8));
            int fatb = fato + 12 + 4 * FileCount;
            entries = fatb + 12;
            int fimb = entries + 16 * FileCount;
            if (FileCount == 0 || fimb + 12 != start ||
                !directory.AsSpan(fato).StartsWith("OTAF"u8) || Int(directory, fato + 4) != fatb - fato ||
                !directory.AsSpan(fatb).StartsWith("BTAF"u8) || Int(directory, fatb + 4) != fimb - fatb ||
                Int(directory, fatb + 8) != FileCount ||
                !directory.AsSpan(fimb).StartsWith("BMIF"u8) || Int(directory, fimb + 4) != 12 ||
                Int(directory, fimb + 8) != dataLength)
                throw new InvalidDataException("Expected a flat model GARC with valid FATO, FATB and FIMB sections.");

            int previousEnd = 0;
            for (int i = 0; i < FileCount; i++)
            {
                var (offset, end, length) = Member(i);
                if (Int(directory, fato + 12 + 4 * i) != i * 16 || Int(directory, entries + i * 16) != 1 ||
                    offset < previousEnd || end < offset || end > dataLength || length < 0 || length > end - offset)
                    throw new InvalidDataException($"Invalid GARC member {i}.");
                previousEnd = end;
            }

            models = Read(0);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    public void Dispose() => source.Dispose();

    // Entry 0 is the lookup table, entries 1 and 2 precede the eight-member model sets.
    public static int FirstMember(int modelIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(modelIndex);
        return checked(3 + 8 * modelIndex);
    }

    /// <summary>Visual variants include cosmetic forms, so these indices differ from Personal forms.</summary>
    public (int FirstModel, int Count, byte Flags) GetSpecies(int species)
    {
        if (species is < 1 or > 721)
            throw new ArgumentOutOfRangeException(nameof(species));
        int offset = (species - 1) * 4;
        if (offset + 4 > models.Length)
            throw new InvalidDataException($"No model table entry for species {species}.");
        int first = ReadUInt16LittleEndian(models.AsSpan(offset));
        int count = models[offset + 2];
        if (count == 0 || FirstMember(first + count) > FileCount)
            throw new InvalidDataException($"Invalid model range for species {species}.");
        return (first, count, models[offset + 3]);
    }

    private static int Int(ReadOnlySpan<byte> data, int offset) => ReadInt32LittleEndian(data[offset..]);

    private (int Start, int End, int Length) Member(int index)
    {
        if ((uint)index >= (uint)FileCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        int row = entries + 16 * index;
        return (Int(directory, row + 4), Int(directory, row + 8), Int(directory, row + 12));
    }

    private void ReadAt(int offset, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            int read = RandomAccess.Read(source, destination, offset);
            if (read == 0)
                throw new EndOfStreamException("Unexpected end of GARC.");
            offset += read;
            destination = destination[read..];
        }
    }

    /// <summary>Return an independent, decompressed member. PC/PT/etc. containers stay intact.</summary>
    public byte[] Read(int index)
    {
        var (offset, _, length) = Member(index);
        if (length > MaxMember)
            throw new InvalidDataException($"GARC member {index} is too large.");
        var raw = new byte[length];
        ReadAt(directory.Length + offset, raw);
        if (raw.Length == 0 || raw[0] != 0x11)
            return raw;

        int size = raw.Length >= 4 ? Int(raw, 0) >>> 8 : -1;
        if (size == 0)
            size = raw.Length >= 8 ? Int(raw, 4) : -1;
        if (size is < 0 or > MaxMember)
            throw new InvalidDataException($"Invalid LZ11 size in GARC member {index}.");

        using var input = new MemoryStream(raw, writable: false);
        var result = new byte[size];
        using var output = new MemoryStream(result);
        try
        {
            LZSS.Decompress(input, length, output);
        }
        catch (TooMuchInputException ex)
        {
            if (raw.AsSpan((int)ex.ReadBytes).ContainsAnyExcept((byte)0, (byte)0xFF))
                throw new InvalidDataException($"Unexpected data after LZ11 stream in GARC member {index}.", ex);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            throw new InvalidDataException($"Corrupt LZ11 data in GARC member {index}.", ex);
        }
        return result;
    }

    /// <summary>Write a new archive. Only changed members are re-encoded. Never replace an existing file.</summary>
    public void Export(string newPath, IReadOnlyDictionary<int, byte[]> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        foreach (var (index, bytes) in changes)
        {
            _ = Member(index);
            if (bytes == null || bytes.Length > MaxMember)
                throw new InvalidDataException($"Invalid replacement for GARC member {index}.");
        }
        var destination = Path.GetFullPath(newPath);
        if (File.Exists(destination))
            throw new IOException("Choose a new filename. Existing archives cannot be overwritten.");

        var temp = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (output)
                Rebuild(output, changes);
            File.Move(temp, destination);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    private void Rebuild(Stream output, IReadOnlyDictionary<int, byte[]> changes)
    {
        byte[] updated = (byte[])directory.Clone();
        var buffer = new byte[128 * 1024];
        output.Position = updated.Length;
        int copied = 0, largest = 0, largestPadded = 0;
        Span<byte> type = stackalloc byte[1];
        for (int i = 0; i < FileCount; i++)
        {
            var (start, end, length) = Member(i);
            CopyUntil(start);
            int newStart = checked((int)output.Position - updated.Length);
            if (changes.TryGetValue(i, out var bytes))
            {
                if (length > 0)
                    ReadAt(directory.Length + start, type);
                if (length > 0 && type[0] == 0x11)
                {
                    if (bytes.Length > 0xFFFFFF)
                        throw new InvalidDataException($"Replacement {i} exceeds the pk3DS LZ11 compressor limit.");
                    if (bytes.Length == 0)
                        output.Write([0x11, 0, 0, 0, 0, 0, 0, 0]);
                    else
                    {
                        using var input = new MemoryStream(bytes, writable: false);
                        LZSS.Compress(input, bytes.Length, output, original: true);
                    }
                }
                else
                    output.Write(bytes);

                length = checked((int)output.Position - updated.Length - newStart);
                int pad = (alignment - length % alignment) % alignment;
                for (int j = 0; j < pad; j++)
                    output.WriteByte(0xFF);
                copied = end;
            }
            else
                CopyUntil(end); // Includes original compression stream and padding.

            int newEnd = checked((int)output.Position - updated.Length);
            var row = updated.AsSpan(entries + 16 * i);
            WriteInt32LittleEndian(row[4..], newStart);
            WriteInt32LittleEndian(row[8..], newEnd);
            WriteInt32LittleEndian(row[12..], length);
            largest = Math.Max(largest, length);
            largestPadded = Math.Max(largestPadded, newEnd - newStart);
        }
        CopyUntil(dataLength);
        int total = checked((int)output.Position);
        WriteInt32LittleEndian(updated.AsSpan(0x14), total);
        WriteInt32LittleEndian(updated.AsSpan(updated.Length - 4), total - updated.Length);
        if (Int(directory, 4) == 0x24)
        {
            WriteInt32LittleEndian(updated.AsSpan(0x18), largestPadded);
            WriteInt32LittleEndian(updated.AsSpan(0x1C), largest);
        }
        else
            WriteInt32LittleEndian(updated.AsSpan(0x18), largest);

        output.Position = 0;
        output.Write(updated);

        void CopyUntil(int target)
        {
            while (copied < target)
            {
                var slice = buffer.AsSpan(0, Math.Min(buffer.Length, target - copied));
                ReadAt(directory.Length + copied, slice);
                output.Write(slice);
                copied += slice.Length;
            }
        }
    }
}
