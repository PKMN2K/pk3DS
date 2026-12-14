using System;
using System.IO;
using System.Linq;
using System.Numerics;
using pk3DS.Core.CTR;
using pk3DS.Core.Oras;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class GfMotionChecks
{
    public static void Run()
    {
        var gf1 = MakeGf1();
        var gf2 = MakeGf2();
        var modern = Mini.PackMini([[], gf2, "other"u8.ToArray()], "PC");
        var legacy = Mini.PackMini([gf1, new byte[8]], "PB");
        TestLegacy(OrasGfMotion.Decode(legacy).Single());
        TestLegacy(OrasGfMotion.Decode(gf1).Single());
        TestModern(OrasGfMotion.Decode(modern).Single());
        TestModern(OrasGfMotion.Decode(gf2).Single());

        var packed = new byte[8 + gf2.Length];
        WriteInt32LittleEndian(packed, 1);
        WriteInt32LittleEndian(packed.AsSpan(4), 4);
        gf2.CopyTo(packed, 8);
        TestModern(OrasGfMotion.Decode(packed).Single());
        if (OrasGfMotion.Decode("BCH\0"u8.ToArray()).Length != 0)
            throw new Exception("BCH mistaken for a GF motion.");
        MustFail(legacy[..^1]);
        MustFail(gf1[..^1]);
        MustFail(gf2[..^1]);
        WriteSingleLittleEndian(gf1.AsSpan(gf1.Length - 4), float.NaN);
        MustFail(gf1);
        WriteUInt16LittleEndian(gf2.AsSpan(68 + 24 + 6), 400);
        MustFail(gf2);
    }

    private static void TestLegacy(OrasMotion clip)
    {
        var scale = new Vector3(2, 3, 4);
        var rotation = Quaternion.Identity;
        var translation = Vector3.Zero;
        clip.Sample(0, 5, ref scale, ref rotation, ref translation);
        if (clip.Frames != 10 || clip.Bones.Single() != "Root" || !clip.WorldTranslations.Single() ||
            scale != new Vector3(2, 3, 4) || translation != new Vector3(3, 0, 2.5f) ||
            Vector3.Distance(Vector3.Transform(Vector3.UnitY, rotation), Vector3.UnitZ) > 1e-5f)
            throw new Exception("Incorrect GF1 translation, tangent scale or Euler rotation.");
    }

    private static void TestModern(OrasMotion clip)
    {
        var scale = Vector3.One;
        var rotation = Quaternion.Identity;
        var translation = new Vector3(3, 0, 5);
        clip.Sample(0, 150, ref scale, ref rotation, ref translation);
        if (clip.Frames != 300 || !clip.Loop || clip.Bones.Single() != "Root" ||
            translation != new Vector3(3, 7, 5) || scale != new Vector3(2, 1, 1) ||
            Vector3.Distance(Vector3.Transform(Vector3.UnitY, rotation), Vector3.UnitZ) > 1e-5f)
            throw new Exception("Incorrect GF2 scaling, quantized translation or half-angle rotation.");
    }

    private static byte[] MakeGf1()
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(3); w.Write(16); w.Write(0); w.Write(84); // skeleton, empty slot, clip
        w.Write(new byte[] { 2, 0, 0, 8, 0 });
        w.Write("Root\0"u8);
        w.Write((ushort)0);
        w.Write(new byte[56]); // two bind transforms
        int[] codes = [0, 0, 1, 1, 1, 6, 0, 7, 2, 0, 0, 1];
        w.Write((ushort)codes.Length); w.Write((ushort)10);
        ulong bits = 0;
        for (int i = 0; i < codes.Length; i++)
            bits |= (ulong)codes[i] << (3 * i);
        for (int i = 0; i < 6; i++)
            w.Write((byte)(bits >> (8 * i)));
        w.Write((ushort)0); // both curves have only implicit endpoints
        w.Write(1f); w.Write(5f);
        w.Write(0f); w.Write(30f); w.Write(0f); w.Write(-30f);
        return stream.ToArray();
    }

    private static byte[] MakeGf2()
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(0x60000); w.Write(2);
        w.Write(0); w.Write(36); w.Write(32);
        w.Write(1); w.Write(84); w.Write(68);
        w.Write(300); w.Write(1); w.Write(new byte[28]);
        w.Write(1); w.Write(8); w.Write((byte)4); w.Write("Root"u8); w.Write(new byte[3]);
        w.Write(5 | 3 << 9 | 4 << 21); w.Write(60);
        // Scale X uses uncompressed 16-bit times and float values.
        w.Write(2); w.Write((ushort)0); w.Write((ushort)300);
        w.Write(1f); w.Write(0f); w.Write(3f); w.Write(0f);
        w.Write(MathF.PI / 4); // constant half-angle
        // Translation Y is quantized from 5 to 9.
        w.Write(2); w.Write((ushort)0); w.Write((ushort)300);
        w.Write(4f); w.Write(5f); w.Write(0f); w.Write(0f);
        w.Write(0); w.Write(65535);
        return stream.ToArray();
    }

    private static void MustFail(byte[] data)
    {
        try { OrasGfMotion.Decode(data); }
        catch (InvalidDataException) { return; }
        throw new Exception("Malformed GF motion accepted.");
    }
}
