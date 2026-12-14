using System;
using System.Collections.Generic;
using System.IO;
using pk3DS.Core.Oras;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class ArchiveChecks
{
    public static void MakeArchive(string path, byte[] modelMember, byte[] textureMember)
    {
        byte[][] files = [[0, 0, 1, 1], [], [], modelMember, textureMember, textureMember, [], [], [], [], []];
        File.WriteAllBytes(path, Pack(4, files));
    }

    public static void Run()
    {
        var dir = Directory.CreateTempSubdirectory("oras-garc-");
        try
        {
            foreach (int version in new[] { 4, 6 })
                Check(dir.FullName, version);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static void Check(string dir, int version)
    {
        string input = Path.Combine(dir, $"original-{version}");
        string copy = Path.Combine(dir, $"unedited-{version}");
        string edited = Path.Combine(dir, $"edited-{version}");
        string broken = Path.Combine(dir, $"broken-{version}");
        byte[] source = Fixture(version);
        File.WriteAllBytes(input, source);
        using var archive = new OrasArchive(input);
        Require(archive.FileCount == 27 && archive.GetSpecies(1) == (0, 1, 1));
        Require(archive.GetSpecies(2) == (1, 2, 3));
        Require(OrasArchive.FirstMember(0) == 3 && OrasArchive.FirstMember(2) == 19);
        Require(archive.Read(3).AsSpan().SequenceEqual("PCABC"u8));
        Expect<ArgumentOutOfRangeException>(() => archive.Read(27));
        Expect<ArgumentOutOfRangeException>(() => archive.GetSpecies(0));
        Expect<InvalidDataException>(() => archive.GetSpecies(3));
        var changes = new Dictionary<int, byte[]>();
        archive.Export(copy, changes);
        Require(File.ReadAllBytes(copy).AsSpan().SequenceEqual(source));
        Expect<IOException>(() => archive.Export(input, changes));
        Expect<IOException>(() => archive.Export(copy, changes));
        changes[27] = [1];
        Expect<ArgumentOutOfRangeException>(() => archive.Export(edited, changes));
        Require(!File.Exists(edited));
        changes.Clear();

        changes[3] = "PC-ABCD-ABCD-ABCD-ABCD-ABCD-ABCD"u8.ToArray();
        changes[5] = "PT-new-shiny-texture"u8.ToArray();
        archive.Export(edited, changes);
        using var result = new OrasArchive(edited);
        var raw = File.ReadAllBytes(edited);
        Require(Stored(raw, 3)[0] == 0x11 && Stored(raw, 5)[0] == 'P');
        for (int i = 0; i < archive.FileCount; i++)
        {
            if (changes.TryGetValue(i, out var expected))
                Require(result.Read(i).AsSpan().SequenceEqual(expected));
            else // Includes unmodified LZ11 stream, empty file and non-standard padding bytes.
                Require(Stored(raw, i).SequenceEqual(Stored(source, i)));
        }
        Require(File.ReadAllBytes(input).AsSpan().SequenceEqual(source));

        WriteInt32LittleEndian(source.AsSpan(Row(source, 3) + 8), int.MaxValue);
        File.WriteAllBytes(broken, source);
        Expect<InvalidDataException>(() => new OrasArchive(broken).Dispose());
    }

    private static int Row(byte[] data, int i) =>
        ReadInt32LittleEndian(data.AsSpan(4)) + 24 + 4 * 27 + 16 * i;

    private static ReadOnlySpan<byte> Stored(byte[] data, int i)
    {
        int row = Row(data, i);
        int start = ReadInt32LittleEndian(data.AsSpan(row + 4));
        int end = ReadInt32LittleEndian(data.AsSpan(row + 8));
        return data.AsSpan(ReadInt32LittleEndian(data.AsSpan(16)) + start, end - start);
    }

    // Independent fixture. One single-model species and one with two visual variants.
    private static byte[] Fixture(int version)
    {
        byte[][] files = new byte[27][];
        for (int i = 0; i < files.Length; i++)
            files[i] = [(byte)'P', (byte)'B', (byte)i];
        files[0] = [0, 0, 1, 1, 1, 0, 2, 3];
        files[1] = [];
        files[3] = [0x11, 5, 0, 0, 0, 80, 67, 65, 66, 67];
        files[4] = [0x11, 5, 0, 0, 0, 80, 84, 65, 66, 67];
        return Pack(version, files);
    }

    private static byte[] Pack(int version, byte[][] files)
    {
        int header = version == 4 ? 28 : 36;
        int align = version == 4 ? 4 : 16;
        int start = header + 36 + files.Length * 20;
        int largest = 0;
        foreach (byte[] bytes in files)
            largest = Math.Max(largest, bytes.Length);
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("CRAG"u8);
        writer.Write(header);
        writer.Write((ushort)0xFEFF);
        writer.Write((ushort)(version << 8));
        writer.Write(4);
        writer.Write(start);
        writer.Write(0);
        if (version == 6) writer.Write((largest + align - 1) & -align);
        writer.Write(largest);
        if (version == 6) writer.Write(align);
        writer.Write("OTAF"u8);
        writer.Write(12 + 4 * files.Length);
        writer.Write((ushort)files.Length);
        writer.Write(ushort.MaxValue);
        for (int i = 0; i < files.Length; i++)
            writer.Write(16 * i);
        writer.Write("BTAF"u8);
        writer.Write(12 + 16 * files.Length);
        writer.Write(files.Length);
        int pos = 0;
        foreach (byte[] bytes in files)
        {
            writer.Write(1);
            writer.Write(pos);
            pos += (bytes.Length + align - 1) & -align;
            writer.Write(pos);
            writer.Write(bytes.Length);
        }
        writer.Write("BMIF"u8);
        writer.Write(12);
        writer.Write(pos);
        foreach (byte[] bytes in files)
        {
            writer.Write(bytes);
            while ((output.Position - start) % align != 0)
                writer.Write((byte)0xCC);
        }
        output.Position = 20;
        writer.Write(start + pos);
        return output.ToArray();
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("ORAS archive check failed.");
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
