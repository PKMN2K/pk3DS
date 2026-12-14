using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using pk3DS.Core.Oras;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class MeshChecks
{
    // Hand-built ORAS-layout quad. No commercial model data is used.
    public static byte[] MakeModel()
    {
        byte[] b = new byte[0x670];
        void Word(int at, uint value) => WriteUInt32LittleEndian(b.AsSpan(at), value);
        void Float(int at, float value) => WriteSingleLittleEndian(b.AsSpan(at), value);
        void Pair(int at, uint offset, uint count)
        {
            Word(at, offset);
            Word(at + 4, count);
        }

        "BCH\0"u8.CopyTo(b);
        b[4] = b[5] = 0x21;
        Pair(8, 0x80, 0x400); // content, strings
        Pair(16, 0x480, 0x580); // GPU, raw
        Pair(24, 0x600, 0x640); // raw extension, relocations
        Pair(32, 0x380, 0x80);
        Pair(40, 0x100, 0x80);
        Pair(48, 0x40, 0x30);
        Pair(0x80, 0xC0, 1);
        Word(0x140, 0xD0);
        Pair(0x150 + 0x34, 0x160, 1); // material
        Pair(0x150 + 0x40, 0x190, 1); // mesh
        Pair(0x150 + 0x70, 0x200, 1); // skeleton
        Pair(0x150 + 0x7C, 0x268, 1); // node visibility
        Word(0x1E0 + 0x1C, 1);
        "Body\0"u8.CopyTo(b.AsSpan(0x401));
        Pair(0x218, 0, 24);
        Pair(0x220, 0x270, 1);
        Word(0x284, 0xFFFF); // root
        for (int i = 0; i < 3; i++)
            Float(0x288 + 4 * i, 1);
        Float(0x2A0, .5f); // root translation
        Word(0x2E8, 1);
        Word(0x2F0, 0x10002); // rigid, one bone
        Pair(0x31C, 0x80, 4);

        // One consecutive command writes attributes, address, permutation and stride.
        Pair(0x480, 0x6A, 0x804F0201); // position: short3, uv: short2
        Pair(0x490, 0x10, 0x200A0000);
        Pair(0x498, 0x40, 0xF02BB);
        Pair(0x4A0, 0x80000006, 0xF02C0);
        Pair(0x4A8, 0, 0xBF02C1); // WZYX vectors in uniforms 6, 7, 8
        Float(0x4C8, .5f);
        Float(0x4D8, 1f / 256);
        Pair(0x500, 0, 0xF0227);
        Pair(0x508, 6, 0xF0228);

        short[] xyzuv = [-3,-2,0,0,0, 1,-2,0,256,0, 1,2,0,256,256, -3,2,0,0,256];
        for (int i = 0; i < xyzuv.Length; i++)
            WriteInt16LittleEndian(b.AsSpan(0x580 + 2 * i), xyzuv[i]);
        byte[] faces = [0,0,1,0,2,0, 0,0,2,0,3,0];
        faces.CopyTo(b, 0x600);

        Pair(0x640, (0x26u << 25) | 3, (0x2Cu << 25) | 32); // normal vertices, extended ushort indices
        uint[] ptrs = [0x80, 0x140, 0x184, 0x190, 0x1C0, 0x1CC, 0x220];
        for (int i = 0; i < ptrs.Length; i++)
            Word(0x648 + 4 * i, (ptrs[i] - 0x80) / 4);
        Word(0x664, (1u << 25) | 0x17C);
        Pair(0x668, (2u << 25) | 0x66, (2u << 25) | 0xA7);
        return b;
    }

    public static void Run()
    {
        byte[] b = MakeModel();
        OrasMesh mesh = OrasMesh.Decode(b).Single();
        if (mesh.Texture != "Body" || mesh.Positions.Length != 4 ||
            mesh.Positions[0] != new Vector3(-1, -1, 0) || mesh.Positions[2] != new Vector3(1, 1, 0) ||
            mesh.UV[2] != Vector2.One || !mesh.Indices.SequenceEqual(new[] { 0, 1, 2, 0, 2, 3 }) ||
            !b.SequenceEqual(MakeModel()))
            throw new Exception("Incorrect BCH bind pose, triangle indices or texture mapping.");
        TestRelocations(mesh);
        TestMaterial();

        b[0x2F0] = 1;
        var smooth = OrasMesh.Decode(b).Single();
        if (smooth.Positions[0].X != -1.5f)
            throw new Exception("Smooth skinning must use model-space vertices.");
        TestObj(mesh, smooth);

        b[0x2E8] = 0;
        if (OrasMesh.Decode(b).Length != 0)
            throw new Exception("Hidden mesh included.");
        foreach (int offset in new[] { 4, 0x87, 0x2F2, 0x601, 0x50B, 0x2B, 0x49F })
        {
            b = MakeModel();
            b[offset] = 255;
            MustFail(b);
        }
        b = MakeModel();
        b[0x284] = b[0x285] = 0;
        MustFail(b); // circular skeleton
        MustFail(b[..^1]);
    }

    private static void TestMaterial()
    {
        byte[] b = MakeModel();
        void Word(int at, uint value) => WriteUInt32LittleEndian(b.AsSpan(at), value);
        void Float(int at, float value) => WriteSingleLittleEndian(b.AsSpan(at), value);
        // Synthetic shadow pass and attack node, with a two-sampler material.
        "Test_shadow\0"u8.CopyTo(b.AsSpan(0x410));
        "Test_LTutaSkin\0"u8.CopyTo(b.AsSpan(0x420));
        "Mask\0"u8.CopyTo(b.AsSpan(0x430));
        Word(0x1D4, 0x10);
        Word(0x1D8, 1);
        Word(0x1DC, 0x90);
        Word(0x124, 0x20);
        Word(0x1E0, 0x2A8); // parameters at 0x328
        Word(0x1F8, 0x1C8); // mappers at 0x248
        Word(0x204, 0x30);
        b[0x249] = 3;
        b[0x24A] = 2;
        b[0x269] = b[0x26A] = 2;
        b[0x334] = b[0x364] = 1;
        Float(0x338, -4);
        Float(0x33C, 4);
        Float(0x344, 1);
        Float(0x368, 1);
        Float(0x36C, 1);
        Float(0x374, 1.75f);
        Word(0x3F0, 0xA0);
        Word(0x3F4, 4);
        Word(0x520, 0x00540000); // stage 3 alpha sources
        Word(0x524, 0x802F00D8); // consecutive, three registers
        Word(0x52C, 0x00010000); // modulate
        var tex = OrasTexture.Decode(TextureChecks.MakeTexture()).Single();
        var other = TextureChecks.MakeTexture();
        "Mask"u8.CopyTo(other.AsSpan(0x160));
        var mask = OrasTexture.Decode(other).Single();
        var mesh = OrasMesh.Decode(b).Single();
        var draw = OrasMesh.Bind([mesh], [mask, tex]).Single();
        if (!mesh.IsShadow || !mesh.IsVine || mesh.UV[2] != Vector2.One ||
            draw.Pixels != tex.Pixels || draw.WrapU != 3 || draw.WrapV != 2 ||
            draw.UV[0] != new Vector2(4, 0) || draw.UV[2] != new Vector2(0, 4) ||
            draw.AlphaMask.Pixels != mask.Pixels || draw.AlphaMask.UV[2] != new Vector2(-.75f, 1))
            throw new Exception("Incorrect material, alpha mask or model metadata.");
        Word(0x52C, 0);
        if (OrasMesh.Bind(OrasMesh.Decode(b), [tex, mask]).Single().AlphaMask.Pixels != null)
            throw new Exception("Unused normal map applied as alpha.");
        "BodyId\0"u8.CopyTo(other.AsSpan(0x160));
        var id = OrasTexture.Decode(other).Single();
        if (OrasMesh.Bind([mesh], [mask, id]).Single().Pixels != id.Pixels)
            throw new Exception("ID map was not bound to its matching material.");
        Float(0x338, float.NaN);
        MustFail(b);
    }

    private static void TestRelocations(OrasMesh expected)
    {
        // Use byte indices in the ordinary raw section and vertices in the
        // extended section, each with a nonzero section-relative address.
        byte[] b = MakeModel();
        b.AsSpan(0x580, 40).CopyTo(b.AsSpan(0x610));
        b.AsSpan(0x580, 40).Clear();
        byte[] faces = [0, 1, 2, 0, 2, 3];
        faces.CopyTo(b, 0x5C0);
        WriteUInt32LittleEndian(b.AsSpan(0x48C), 0x10);
        WriteUInt32LittleEndian(b.AsSpan(0x500), 0x40);
        WriteUInt32LittleEndian(b.AsSpan(0x640), (0x2Bu << 25) | 3);
        WriteUInt32LittleEndian(b.AsSpan(0x644), (0x28u << 25) | 32);
        var actual = OrasMesh.Decode(b).Single();
        if (!actual.Positions.SequenceEqual(expected.Positions) || !actual.UV.SequenceEqual(expected.UV) ||
            !actual.Indices.SequenceEqual(expected.Indices))
            throw new Exception("Incorrect BCH section selection or index width.");
    }

    private static void TestObj(OrasMesh rigid, OrasMesh smooth)
    {
        string path = Path.GetTempFileName();
        var saved = CultureInfo.CurrentCulture;
        try
        {
            var testCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            testCulture.NumberFormat.NumberDecimalSeparator = ",";
            CultureInfo.CurrentCulture = testCulture;
            OrasMesh.ExportObj(path, [rigid, smooth]);
            var obj = File.ReadAllLines(path);
            if (!obj.Contains("v -1.5 -1 0") || !obj.Contains("vt 1 1") ||
                !obj.Contains("f 1/1 2/2 3/3") || !obj.Contains("f 5/5 7/7 8/8"))
                throw new Exception("OBJ coordinates or global position/UV indices are incorrect.");
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
            File.Delete(path);
        }
    }

    private static void MustFail(byte[] b)
    {
        try { OrasMesh.Decode(b); }
        catch (InvalidDataException) { return; }
        throw new Exception("Accepted a malformed mesh.");
    }
}
