using System;
using System.IO;
using System.Linq;
using System.Numerics;
using pk3DS.Core.CTR;
using pk3DS.Core.Oras;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class MotionChecks
{
    // This synthetic clip matches SPICA's v0x21 serialization byte for byte.
    // Root rises two units over ten frames and returns. Z is a constant.
    public static byte[] MakeMotion()
    {
        byte[] b = new byte[0x2E0];
        void Word(int p, uint value) => WriteUInt32LittleEndian(b.AsSpan(p), value);
        void Float(int p, float value) => WriteSingleLittleEndian(b.AsSpan(p), value);
        "BCH\0"u8.CopyTo(b);
        Word(4, 0xA66F2121);
        Word(8, 0x44);
        Word(12, 0x244);
        Word(16, 0x250);
        Word(20, 0x280);
        Word(24, 0x280);
        Word(28, 0x280);
        Word(32, 0x200);
        Word(36, 10);
        Word(52, 0x60);
        Word(64, 1);
        for (int i = 0; i < 15; i++)
            Word(0x4C + 12 * i, (uint)(0xB4 + i * 12 + (i >= 8 ? 4 : 0) + (i > 8 ? 12 : 0)));
        Word(0xA4, 0x114); // skeletal animation pointer table
        Word(0xA8, 1);
        Word(0x158, 0x178);
        Word(0x15C, uint.MaxValue); // name tree
        Word(0x160, 1);
        Word(0x168, 0x16);
        Word(0x16C, 0x10000);
        Word(0x170, 1);
        Word(0x1BC, 1); // clip name
        Word(0x1C0, 0x10001); // looping, one curve
        Float(0x1C4, 20);
        Word(0x1C8, 0x190);
        Word(0x1CC, 1);
        Word(0x1D4, 0x194);
        Word(0x1D8, 5); // bone name
        Word(0x1DC, 4u << 16); // SRT
        Word(0x1E0, 0x007F8000); // omit scale, rotation and X
        Word(0x200, 0x1C4);
        Float(0x204, 1);
        Float(0x20C, 20);
        Word(0x214, 0x30601); // linear, two floats per key, three keys
        Float(0x218, 1);
        Float(0x220, 1);
        Float(0x224, 1f / 20);
        Word(0x228, 0x1E8);
        Float(0x234, 10);
        Float(0x238, 2);
        Float(0x23C, 20);
        "\0Nod\0Root\0"u8.CopyTo(b.AsSpan(0x244));
        uint[] relocations =
        [
            2, 5, 8, 11, 14, 17, 20, 23, 24, 26, 29, 32, 35, 38, 41, 44,
            0x45, 0x61, 0x64, 0x79, 0x6F, 0x0200012C, 0x02000178, 0x02000194,
        ];
        for (int i = 0; i < relocations.Length; i++)
            Word(0x280 + i * 4, relocations[i]);
        return b;
    }

    public static void Run()
    {
        byte[] b = MakeMotion();
        var clip = OrasMotion.Decode(b).Single();
        Check(clip.Name == "Nod" && clip.Loop && clip.Frames == 20 && clip.Bones.Single() == "Root", "directory");
        Check(OrasMotion.Decode(MeshChecks.MakeModel()).Length == 0, "model has no motions");
        var scale = new Vector3(1, 2, 3);
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, .7f);
        var translation = new Vector3(-1, -2, -3);
        var original = rotation;
        clip.Sample(0, 12.5f, ref scale, ref rotation, ref translation);
        Check(translation == new Vector3(-1, 1.5f, 1), "linear and constant channels");
        Check(scale == new Vector3(1, 2, 3) && rotation == original, "missing channels");
        Check(b.SequenceEqual(MakeMotion()), "source immutability");

        TestCurves();
        TestQuaternion();
        TestPose(clip);
        TestBlend(clip);
        TestPlayback();

        foreach (int offset in new[] { 4, 0xA4, 0xA8, 0x1C4, 0x1D8, 0x200, 0x214, 0x228, 0x238 })
        {
            b = MakeMotion();
            WriteUInt32LittleEndian(b.AsSpan(offset), uint.MaxValue);
            try { OrasMotion.Decode(b); }
            catch (InvalidDataException) { continue; }
            throw new Exception($"Accepted malformed BCH motion at {offset:X}.");
        }
    }

    private static void TestCurves()
    {
        byte[] b = MakeMotion();
        var scale = Vector3.One;
        var rotation = Quaternion.Identity;
        var location = Vector3.Zero;
        b[0x214] = 0;
        OrasMotion.Decode(b).Single().Sample(0, 9.5f, ref scale, ref rotation, ref location);
        Check(location.Y == 0, "step interpolation");

        // Packed Hermite64. The first key has outgoing slope .5 per frame.
        b[0x214] = 2;
        b[0x215] = 1;
        b.AsSpan(0x22C, 24).Clear();
        WriteUInt16LittleEndian(b.AsSpan(0x232), 128);
        WriteUInt32LittleEndian(b.AsSpan(0x234), (2u << 12) | 10);
        WriteUInt32LittleEndian(b.AsSpan(0x23C), 20);
        OrasMotion.Decode(b).Single().Sample(0, 5, ref scale, ref rotation, ref location);
        Check(MathF.Abs(location.Y - 1.625f) < 1e-5f, "Hermite tangent in frame units");
    }

    private static void TestQuaternion()
    {
        byte[] b = MakeMotion();
        void Word(int p, uint value) => WriteUInt32LittleEndian(b.AsSpan(p), value);
        b.AsSpan(0x1DC, 0x244 - 0x1DC).Clear();
        Word(0x1DC, 7u << 16);
        Word(0x1E0, 0x28); // only rotation
        Word(0x1E8, 0x1C4);
        Word(0x20C, 0x3F800000);
        Word(0x214, 0x1DC);
        Word(0x218, 2);
        Word(0x22C, 0x3F800000); // identity to a quarter turn around Z
        WriteSingleLittleEndian(b.AsSpan(0x238), MathF.Sqrt(.5f));
        WriteSingleLittleEndian(b.AsSpan(0x23C), MathF.Sqrt(.5f));
        var scale = Vector3.One;
        var rotation = Quaternion.Identity;
        var location = Vector3.Zero;
        OrasMotion.Decode(b).Single().Sample(0, .5f, ref scale, ref rotation, ref location);
        Vector3 expected = new(MathF.Sqrt(.5f), MathF.Sqrt(.5f), 0);
        Check(Vector3.Distance(Vector3.Transform(Vector3.UnitX, rotation), expected) < 1e-5f, "quaternion interpolation");
    }

    private static void TestPose(OrasMotion clip)
    {
        byte[] b = MeshChecks.MakeModel();
        WriteUInt32LittleEndian(b.AsSpan(0x2DC), 0x10);
        "Root\0"u8.CopyTo(b.AsSpan(0x410));
        var meshes = OrasMesh.Decode(b);
        var positions = meshes.Single().Positions;
        var baseline = positions.ToArray();
        var raster = new OrasRasterizer(OrasMesh.Bind(meshes, []));
        var frame = raster.Render(64, 64).ToArray();
        var pose = new OrasPose(meshes, clip);
        Check(pose.MatchedBones == 1, "bone binding");
        pose.Apply(10);
        Check(!frame.SequenceEqual(raster.Render(64, 64)), "raster follows pose");
        pose.Apply(0);
        pose.Apply(5);
        for (int i = 0; i < positions.Length; i++)
            Check(positions[i] == baseline[i] + new Vector3(0, 1, 1), "rigid seek without drift");
        pose.Reset();
        Check(positions.SequenceEqual(baseline) && frame.SequenceEqual(raster.Render(64, 64)), "exact reset");
        "Miss\0"u8.CopyTo(b.AsSpan(0x410));
        Check(new OrasPose(OrasMesh.Decode(b), clip).MatchedBones == 0, "unrelated skeleton");
    }

    private static void TestBlend(OrasMotion clip)
    {
        byte[] b = MeshChecks.MakeModel();
        void Word(int p, uint value) => WriteUInt32LittleEndian(b.AsSpan(p), value);
        // Two bones. The animated child contributes 75 percent of each position.
        Word(0x1C0, 0x2A8);
        Word(0x1C4, 2);
        b.AsSpan(0x280, 0x64).CopyTo(b.AsSpan(0x328));
        b.AsSpan(0x280, 0x64).CopyTo(b.AsSpan(0x38C));
        Word(0x384, 0x10);
        Word(0x390, 0); // parent index
        Word(0x3E8, 0x17);
        "Parent\0Root\0"u8.CopyTo(b.AsSpan(0x410));
        Word(0x2F0, 0x20001);
        Word(0x2F4, 0x10000);
        Word(0x480, 0x556A); // position, UV, two bone indices and two weights
        Word(0x490, 0x3210);
        Word(0x494, 0x40100000);
        Word(0x498, 0x8740);
        for (int vertex = 0x580; vertex < 0x5C0; vertex += 16)
            Word(vertex + 10, 0x4B190100);
        var meshes = OrasMesh.Decode(b);
        var pose = new OrasPose(meshes, clip);
        var positions = meshes.Single().Positions;
        var original = positions[0];
        pose.Apply(10);
        Check(Vector3.Distance(positions[0], original + new Vector3(0, 1.5f, .75f)) < 1e-5f, "smooth blend and inverse bind");
        pose.Reset();
        Check(positions[0] == original, "smooth reset");
    }

    private static void TestPlayback()
    {
        byte[] model = MeshChecks.MakeModel();
        "Root\0"u8.CopyTo(model.AsSpan(0x410));
        WriteUInt32LittleEndian(model.AsSpan(0x2DC), 0x10); // bone
        WriteUInt32LittleEndian(model.AsSpan(0x1D8), 1);
        WriteUInt32LittleEndian(model.AsSpan(0x1DC), 0x90);
        WriteUInt32LittleEndian(model.AsSpan(0x124), 0x10); // mesh node
        var meshes = OrasMesh.Decode(model);
        var original = meshes[0].Positions.ToArray();

        byte[] b = MakeMotion();
        void Word(int p, uint value) => WriteUInt32LittleEndian(b.AsSpan(p), value);
        // Repurpose unused name tree space for an optional mesh visibility clip.
        Word(0xBC, 0x12C);
        Word(0xC0, 1);
        Word(0x170, 0x130);
        Word(0x174, 1);
        Word(0x178, 0x200);
        WriteSingleLittleEndian(b.AsSpan(0x17C), 20);
        Word(0x180, 0x148);
        Word(0x184, 1);
        Word(0x18C, 0x14C);
        Word(0x190, 5);
        Word(0x194, 0x80031);
        WriteSingleLittleEndian(b.AsSpan(0x19C), 20);
        Word(0x1A4, 0x168);
        Word(0x1A8, 21);
        Word(0x1AC, 0x100001); // show at frames 0 and 20
        var clip = OrasPlayback.ReadClips(Mini.PackMini([b], "BS")).Single();
        Check(clip.IsVisible("Root", 0) == true && clip.IsVisible("Root", 1) == false &&
            clip.IsVisible("Root", 20) == true && clip.IsVisible("Other", 0) == null, "visibility bit order");

        var player = new OrasPlayback(meshes, []);
        player.Select(clip);
        Check(player.AtRest && player.MatchedBones == 1, "selection");
        Check(player.Advance(.25, .5f, false) && player.Frame == 3.75f && player.Triangles == 0, "half speed");
        Check(player.Advance(1, 2, true) && player.Frame == 3.75f, "multi-loop overshoot");
        player.Seek(5);
        player.SetTextures(OrasTexture.Decode(TextureChecks.MakeTexture()));
        Check(!player.AtRest && player.Frame == 5 && meshes[0].Positions[0] == original[0] + new Vector3(0, 1, 1),
            "palette change retains pose");
        Check(!player.Advance(1, 1, false) && player.Frame == 20 && player.Triangles == 2, "non-looping last frame");
        player.Stop();
        Check(player.AtRest && player.Frame == 0 && meshes[0].Positions.SequenceEqual(original), "stop restores bind");
        player.Select(null);
        Check(!player.Advance(1, 1, true) && player.Motion == null, "cleared clip stays stopped");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition)
            throw new Exception($"Motion check failed for {label}.");
    }
}
