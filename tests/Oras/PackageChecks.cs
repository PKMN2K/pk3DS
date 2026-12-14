using System;
using System.IO;
using pk3DS.Core.Oras;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class PackageChecks
{
    public static void Run()
    {
        var model = Bch(1);
        var normal = Bch(2, table: 3);
        var anim = Bch(3, table: 8);
        var pc = Single("PC"u8, model);
        var pt = Single("PT"u8, normal);
        var pb = Single("PB"u8, Single("PF"u8, anim));
        var combined = OhanaPackage.Preview(pc, pt, pb);
        Check(combined.AsSpan(0, 4).SequenceEqual("PC\x03\0"u8));
        for (int i = 0; i <= 3; i++)
            Check(ReadInt32LittleEndian(combined.AsSpan(4 + (4 * i))) == 20 + i * model.Length);
        var unpacked = OhanaPackage.Unpack(combined);
        Check(unpacked.Length == 3);
        Equal(model, unpacked[0]);
        Equal(normal, unpacked[1]);
        Equal(anim, unpacked[2]);
        Equal(model, OhanaPackage.Unpack(model)[0]);
        Equal(Bch(5), OhanaPackage.Replace(model, 0, Bch(5)));

        // Two BCHs, one empty slot and a metadata slot. Include header slack and
        // trailing bytes so an accidental rebuild of the entire wrapper is visible.
        var archive = new byte[32 + model.Length + normal.Length + 4];
        "PT\x04\0"u8.CopyTo(archive);
        var offsets = new[] { 28, 28 + model.Length, 28 + model.Length, 32 + model.Length, archive.Length - 4 };
        for (int i = 0; i < offsets.Length; i++)
            WriteInt32LittleEndian(archive.AsSpan(4 + (4 * i)), offsets[i]);
        archive[27] = 77;
        archive[^1] = 99;
        archive[offsets[2]] = 5;
        model.CopyTo(archive, offsets[0]);
        normal.CopyTo(archive, offsets[3]);
        var longer = Bch(4, 28);
        var revised = OhanaPackage.Replace(archive, 0, longer);
        Check(revised.Length == archive.Length + 28);
        Check(revised[27] == 77 && revised[^1] == 99);
        Check(revised.AsSpan(offsets[1] + 28).SequenceEqual(archive.AsSpan(offsets[1])));
        Equal(longer, OhanaPackage.Unpack(revised)[0]);
        Equal(normal, OhanaPackage.Unpack(revised)[1]);
        Equal(archive, OhanaPackage.Replace(revised, 0, model));
        var longerTexture = Bch(4, 28, 3);
        Equal(archive, OhanaPackage.Replace(OhanaPackage.Replace(archive, 1, longerTexture), 1, normal));

        // An independently encoded, literal-only LZ11 member exercises re-compression.
        var compressed = Single("PT"u8, Literal(normal));
        Equal(normal, OhanaPackage.Unpack(compressed)[0]);
        Equal(compressed, OhanaPackage.Replace(compressed, 0, normal));
        var recompressed = OhanaPackage.Replace(compressed, 0, longerTexture);
        Check(recompressed[12] == 0x11);
        Equal(longerTexture, OhanaPackage.Unpack(recompressed)[0]);
        var longerAnimation = Bch(4, 28, 8);
        Equal(longerAnimation, OhanaPackage.Unpack(OhanaPackage.Replace(pb, 0, longerAnimation))[0]);

        Bad(() => OhanaPackage.Unpack([80, 67, 1, 0]));
        Bad(() => OhanaPackage.Unpack([0x11, 1, 0, 0]));
        Bad(() => OhanaPackage.Unpack([0x11, 0, 0, 0, 255, 255, 255, 127]));
        Bad(() => OhanaPackage.Replace(model, 0, pt));
        Bad(() => OhanaPackage.Replace(pt, 0, model));
        Bad(() => OhanaPackage.Replace(pb, 0, normal));
        Bad(() => OhanaPackage.Replace(anim, 0, Bch(1, table: 9)));
        Bad(() => OhanaPackage.Replace(model, 0, anim));
        Bad(() => OhanaPackage.Preview());
        Bad(() => OhanaPackage.Unpack(model[..^1]));
        var bad = Bch(7);
        bad[4] = 0x22;
        Bad(() => OhanaPackage.Replace(model, 0, bad));
        bad[4] = 0x21;
        WriteInt32LittleEndian(bad.AsSpan(0x48), int.MaxValue);
        Bad(() => OhanaPackage.Replace(model, 0, bad));
        WriteInt32LittleEndian(bad.AsSpan(0x48), 1);
        WriteInt32LittleEndian(bad.AsSpan(0x44 + 0xb4), 0xc0);
        Bad(() => OhanaPackage.Replace(model, 0, bad));
        archive[20] = 1; // Fourth item ends before it starts.
        archive[21] = 0;
        Bad(() => OhanaPackage.Replace(archive, 0, longer));
        pc[4] = 4; // First item starts inside the offset table.
        Bad(() => OhanaPackage.Unpack(pc));
        for (int i = 0; i < 9; i++)
            pt = Single("PC"u8, pt);
        Bad(() => OhanaPackage.Unpack(pt));
    }

    private static byte[] Bch(byte id, int extra = 0, int table = 0)
    {
        var data = new byte[0x44 + 0xc0 + extra];
        "BCH\0"u8.CopyTo(data);
        data[4] = 0x21;
        data[6] = id;
        data[8] = 0x44;
        WriteInt32LittleEndian(data.AsSpan(0x20), data.Length - 0x44);
        data[0x44 + 12 * table] = 0xb4;
        data[0x44 + 12 * table + 4] = 1;
        data[0x44 + 0xb4] = 0xb8;
        return data;
    }

    private static byte[] Single(ReadOnlySpan<byte> tag, byte[] contents)
    {
        var bytes = new byte[12 + contents.Length];
        tag.CopyTo(bytes);
        bytes[2] = 1;
        bytes[4] = 12;
        WriteInt32LittleEndian(bytes.AsSpan(8), bytes.Length);
        contents.CopyTo(bytes, 12);
        return bytes;
    }

    private static byte[] Literal(byte[] data)
    {
        using var stream = new MemoryStream();
        Span<byte> header = stackalloc byte[4];
        WriteInt32LittleEndian(header, (data.Length << 8) | 0x11);
        stream.Write(header);
        for (int i = 0; i < data.Length; i += 8)
        {
            stream.WriteByte(0);
            stream.Write(data, i, Math.Min(8, data.Length - i));
        }
        return stream.ToArray();
    }

    private static void Equal(byte[] expected, byte[] actual) => Check(expected.AsSpan().SequenceEqual(actual));

    private static void Check(bool ok)
    {
        if (!ok)
            throw new Exception("Ohana package assertion failed.");
    }

    private static void Bad(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Invalid package was accepted.");
    }
}
