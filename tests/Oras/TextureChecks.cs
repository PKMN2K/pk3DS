using System;
using System.IO;
using System.Linq;
using pk3DS.Core.Oras;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class TextureChecks
{
    private const int Raw = 0x200;

    // Synthetic texture BCH with independently laid-out texture metadata and PICA commands.
    public static byte[] MakeTexture()
    {
        byte[] bch = Make(0);
        for (int i = 0; i < 320; ++i)
            WriteUInt32LittleEndian(bch.AsSpan(Raw + 4 * i), (i / 16) % 2 == 0 ? 0x237abaffu : 0xe6f398ffu);
        return bch;
    }

    private static byte[] Make(int format)
    {
        int bpp = new[] { 32, 24, 16, 16, 16, 16, 16, 8, 8, 8, 4, 4, 4, 8 }[format];
        int bytes = bpp * (256 + 64) / 8;
        byte[] b = new byte[Raw + bytes + 16];
        void Word(int p, int v) => WriteInt32LittleEndian(b.AsSpan(p), v);
        "BCH\0"u8.CopyTo(b);
        b[4] = b[5] = 0x21;
        Word(8, 0x80);
        Word(12, 0x160);
        Word(16, 0x180);
        Word(20, Raw);
        Word(28, Raw + bytes);
        Word(32, 0xe0);
        Word(36, 8);
        Word(40, 32);
        Word(44, bytes);
        Word(0x80 + 0x24, 0xb4);
        Word(0x80 + 0x28, 1);
        Word(0x134, 0xb8);
        Word(0x13c, 8);
        b[0x150] = (byte)format;
        b[0x151] = 2;
        "Body"u8.CopyTo(b.AsSpan(0x160));
        Word(0x180, 16 << 16 | 16);
        Word(0x184, 0xf0082);
        Word(0x188, 2);
        Word(0x18c, 0xf0084);
        Word(0x194, 0xf0085);
        Word(0x198, format);
        Word(0x19c, 0xf008e);
        b[^1] = 0x88;
        return b;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run()
    {
        var bch = MakeTexture();
        var t = OrasTexture.Decode(bch).Single();
        Check(t.Name == "Body" && t.Format == "RGBA8" && t.Width == 16 && t.Height == 16 && t.Levels == 2, "Texture metadata");
        Check((uint)t.Pixels[0] == 0xff237aba && (uint)t.Pixels[4] == 0xffe6f398 && t.Pixels[8] == t.Pixels[0], "Tiled color order");
        Check(t.Replace(bch, t.Pixels).SequenceEqual(bch), "No-op import changed authored mipmaps");
        var oddLayout = MakeTexture();
        oddLayout[0x151] = 3;
        Check(!OrasTexture.Decode(oddLayout).Single().CanReplace, "Insufficient mipmap storage accepted");
        int[] image = Enumerable.Range(0, 256).Select(n => unchecked((int)0xff000000) | n * 0x10101).ToArray();
        byte[] edited = t.Replace(bch, image);
        Check(OrasTexture.Decode(edited).Single().Pixels.SequenceEqual(image), "RGBA8 round trip");
        Check(edited[Raw + 1024 + 1] == 8, "2x2 box filtered first mip");
        Check(bch.SequenceEqual(MakeTexture()), "Source was mutated");

        for (int format = 0; format < 14; ++format)
        {
            byte[] input = Make(format);
            var texture = OrasTexture.Decode(input).Single();
            Check(texture.CanReplace, "Format unavailable " + format);
            var output = texture.Replace(input, image);
            Check(output.AsSpan(0, Raw).SequenceEqual(input.AsSpan(0, Raw)) &&
                  output.AsSpan(output.Length - 16).SequenceEqual(input.AsSpan(input.Length - 16)), "BCH metadata changed");
            var reloaded = OrasTexture.Decode(output).Single();
            if (format is not (8 or 11 or 6))
                Check((reloaded.Pixels[15 * 16 + 13] & 255) >= 221, "Color precision " + format);
            Check(reloaded.Pixels.All(c => c >>> 24 == 255), "Alpha " + format);
        }

        // Differential ETC1 with negative delta, opaque and transparent nibbles, both selector planes.
        byte[] etc = Make(13);
        WriteUInt64LittleEndian(etc.AsSpan(Raw), 0xfedcba9876543210UL);
        WriteUInt64LittleEndian(etc.AsSpan(Raw + 8), 0x8787870200010001UL);
        var tc = OrasTexture.Decode(etc).Single();
        Check(tc.Pixels[0] == 0x007c7c7c && (uint)tc.Pixels[2] == 0x887d7d7d && tc.Pixels[16] == 0x11868686, "ETC1 differential and alpha");
        tc.Pixels[0] |= unchecked((int)0xff000000);
        var alphaOnly = tc.Replace(etc, tc.Pixels);
        Check(alphaOnly[Raw] == 0x1f && alphaOnly.AsSpan(Raw + 8, 8).SequenceEqual(etc.AsSpan(Raw + 8, 8)), "Unchanged colors recompressed");
        foreach (int p in new[] { 8, 0x24, 0x134, 0x138, 0x180, 0x190, 0x198 })
        {
            byte[] malformed = MakeTexture();
            WriteInt32LittleEndian(malformed.AsSpan(p), int.MaxValue);
            try { OrasTexture.Decode(malformed); throw new Exception("Malformed texture accepted at " + p); }
            catch (InvalidDataException) { }
        }
    }
}
