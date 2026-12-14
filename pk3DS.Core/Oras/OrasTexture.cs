using System;
using System.IO;
using System.Numerics;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace pk3DS.Core.Oras;

/// <summary>
/// A 2D BCH texture. Pixels are packed ARGB, in the same top-down order as Ohana PNGs.
/// The input and output of Replace are whole BCH files, never the enclosing GARC.
/// </summary>
public sealed class OrasTexture
{
    private enum EncodingId { RGBA8, RGB8, RGBA5551, RGB565, RGBA4, LA8, HiLo8, L8, A8, LA4, L4, A4, ETC1, ETC1A4 }
    private readonly EncodingId codec;
    private readonly int offset, length;
    private readonly byte[] source;
    public string Name { get; }
    public int Width { get; }
    public int Height { get; }
    public int Levels { get; }
    public string Format => codec.ToString();
    public int[] Pixels { get; }
    public bool CanReplace { get; private set; }

    private OrasTexture(byte[] bch, string name, int start, int width, int height, int levels, EncodingId format, int dataEnd, bool flat)
    {
        source = bch;
        Name = name;
        offset = start;
        Width = width;
        Height = height;
        Levels = levels;
        codec = format;
        int size = Size(width, height);
        if (offset > dataEnd - size)
            throw new InvalidDataException($"Texture {name} exceeds the BCH data section.");
        CanReplace = flat && levels <= BitOperations.Log2((uint)Math.Min(width, height)) - 2;
        length = size;
        if (CanReplace)
        {
            for (int level = 1; level < levels; ++level)
                length += Size(width >> level, height >> level);
            CanReplace = offset <= dataEnd - length;
        }
        Pixels = new int[width * height];
        Transfer(bch.AsSpan(offset, size), Pixels, width, height, false);
    }

    private static int Number(ReadOnlySpan<byte> data, int pos)
    {
        if (pos < 0 || pos > data.Length - 4 || ReadInt32LittleEndian(data[pos..]) is not (>= 0 and <= 0x3FFF_FFFF))
            throw new InvalidDataException("Invalid BCH offset or count.");
        return ReadInt32LittleEndian(data[pos..]);
    }

    private static ReadOnlySpan<byte> Region(ReadOnlySpan<byte> data, int pos, int length)
    {
        if (pos < 0 || length < 0 || pos > data.Length - length)
            throw new InvalidDataException("Truncated BCH texture section.");
        return data.Slice(pos, length);
    }

    public static OrasTexture[] Decode(byte[] bch)
    {
        if (bch is not { Length: >= 0x40 } || !bch.AsSpan().StartsWith("BCH\0"u8))
            throw new InvalidDataException("Expected a BCH file.");
        int lengths = bch[4] >= 0x21 ? 0x20 : 0x1c;
        int header = Number(bch, 8), names = Number(bch, 12), gpu = Number(bch, 16), raw = Number(bch, 20);
        var main = Region(bch, header, Number(bch, lengths));
        int count = Number(main, 0x28);
        if (count == 0)
            return [];
        if (count > 1024)
            throw new InvalidDataException("Excessive BCH texture count.");
        var strings = Region(bch, names, Number(bch, lengths + 4));
        var commands = Region(bch, gpu, Number(bch, lengths + 8));
        var payload = Region(bch, raw, Number(bch, lengths + 12));
        if (raw < 0x40 || raw < header + main.Length || raw < names + strings.Length || raw < gpu + commands.Length)
            throw new InvalidDataException("BCH texture data overlaps the headers or commands.");
        var table = Region(main, Number(main, 0x24), count * 4);
        var textures = new OrasTexture[count];
        int totalPixels = 0;
        for (int i = 0; i < count; ++i)
        {
            var record = Region(main, Number(table, i * 4), 0x20);
            int p = Number(record, 0x1c);
            var label = Region(strings, p, strings.Length - p);
            int end = label.IndexOf((byte)0);
            if (end < 0 || end > 4096)
                throw new InvalidDataException("Invalid BCH texture name.");
            string name = Encoding.UTF8.GetString(label[..end]);

            int words = Number(record, 4);
            if (words > 4096)
                throw new InvalidDataException("Excessive BCH texture command count.");
            var list = Region(commands, Number(record, 0), words * 4);
            var (width, height, address, format, flat) = ReadUnit0(list);
            if (!IsDimension(width) || !IsDimension(height) || address < 0 || address >= payload.Length ||
                (uint)format > (uint)EncodingId.ETC1A4 || (totalPixels += width * height) > 16 * 1024 * 1024)
                throw new InvalidDataException($"Invalid or unsupported BCH texture {name}.");
            int levels = Math.Max(1, (int)record[0x19]);
            var texture = new OrasTexture(bch, name, raw + address, width, height, levels, (EncodingId)format,
                raw + payload.Length, flat);
            // Aliased texture storage cannot be safely changed in isolation.
            for (int j = 0; j < i; j++)
            {
                var other = textures[j];
                if (other.offset < texture.offset + texture.length && texture.offset < other.offset + other.length)
                    other.CanReplace = texture.CanReplace = false;
            }
            textures[i] = texture;
        }
        return textures;
    }

    private static bool IsDimension(int n) => n is >= 8 and <= 1024 && BitOperations.IsPow2(n);

    // Each PICA packet stores parameter 0, a header, optional additional parameters, then 8-byte alignment.
    private static (int Width, int Height, int Address, int Type, bool Flat) ReadUnit0(ReadOnlySpan<byte> bytes)
    {
        int width = 0, height = 0, address = -1, type = -1;
        bool flat = true;
        for (int pos = 0; pos < bytes.Length;)
        {
            var pair = Region(bytes, pos, 8);
            uint head = ReadUInt32LittleEndian(pair[4..]);
            int register = (ushort)head, extra = (int)(head >> 20) & 0x7ff;
            var tail = Region(bytes, pos + 8, extra * 4);
            for (int i = 0; i <= extra; ++i)
            {
                int value = ReadInt32LittleEndian(i == 0 ? pair : tail[((i - 1) * 4)..]);
                switch (register)
                {
                    case 0x82: width = value >> 16; height = value & 0xffff; break;
                    case 0x85: address = value; break;
                    case >= 0x86 and <= 0x8a: flat = false; break;
                    case 0x8e: type = value; break;
                }
                if ((head >> 31) != 0) register++;
            }
            pos += 8 + ((extra * 4 + 7) & ~7);
        }
        return (width, height, address, type, flat);
    }

    public byte[] Replace(byte[] originalBch, int[] pixels)
    {
        if (!CanReplace)
            throw new InvalidDataException("This texture has shared storage or an unsupported mipmap layout.");
        if (!originalBch.AsSpan().SequenceEqual(source))
            throw new InvalidDataException("The BCH has changed. Reload its texture list before editing.");
        if (pixels.Length != Width * Height)
            throw new ArgumentException($"Expected {Width} × {Height} pixels.", nameof(pixels));
        byte[] result = (byte[])originalBch.Clone();
        int pos = offset;
        for (int level = 0; level < Levels; ++level)
        {
            int w = Width >> level, h = Height >> level;
            int size = Size(w, h);
            Transfer(result.AsSpan(pos, size), pixels, w, h, true);
            // Retain authored lower levels on a no-op import.
            if (level == 0 && result.AsSpan(pos, size).SequenceEqual(originalBch.AsSpan(pos, size)))
                break;
            if (level + 1 < Levels)
                pixels = HalfSize(pixels, w, h);
            pos += size;
        }
        return result;
    }

    private int[] HalfSize(int[] image, int w, int h)
    {
        bool opaque = codec is EncodingId.RGB8 or EncodingId.RGB565 or EncodingId.HiLo8
            or EncodingId.L4 or EncodingId.L8 or EncodingId.ETC1;
        int[] half = new int[image.Length / 4];
        for (int y = 0; y < h; y += 2)
        for (int x = 0; x < w; x += 2)
        {
            int a = 0, r = 0, g = 0, b = 0;
            for (int i = 0; i < 4; ++i)
            {
                int c = image[(y + i / 2) * w + x + i % 2];
                int alpha = opaque ? 255 : c >>> 24;
                a += alpha;
                r += alpha * ((c >> 16) & 255);
                g += alpha * ((c >> 8) & 255);
                b += alpha * (c & 255);
            }
            half[(y * w >> 2) + x / 2] = a == 0 ? 0 : Argb((a + 2) / 4, r / a, g / a, b / a);
        }
        return half;
    }

    private int Bits => codec switch
    {
        EncodingId.RGBA8 => 32, EncodingId.RGB8 => 24, <= EncodingId.HiLo8 => 16,
        EncodingId.L4 or EncodingId.A4 or EncodingId.ETC1 => 4, _ => 8,
    };

    private int Size(int w, int h) => w * h * Bits / 8;
    private static int Argb(int a, int r, int g, int b) => a << 24 | r << 16 | g << 8 | b;
    private static int Gray(int l, int a = 255) => Argb(a, l, l, l);
    private static int Five(int v) => ((v & 31) << 3) | ((v & 31) >> 2);
    private static int MortonAxis(int n) => (n & 1) | ((n >> 1) & 2) | ((n >> 2) & 4);

    private void Transfer(Span<byte> data, int[] pixels, int w, int h, bool write)
    {
        int bits = Bits, index = 0;
        for (int y = 0; y < h; y += 8)
        for (int x = 0; x < w; x += 8)
        {
            if (codec >= EncodingId.ETC1)
            {
                for (int quadrant = 0; quadrant < 4; quadrant++)
                {
                    int origin = (y + quadrant / 2 * 4) * w + x + quadrant % 2 * 4;
                    Etc(data.Slice(index * bits / 8, bits * 2), pixels, origin, w, write);
                    index += 16;
                }
                continue;
            }
            for (int n = 0; n < 64; n++, index++)
            {
                int pos = (y + MortonAxis(n >> 1)) * w + x + MortonAxis(n);
                var span = data[(index * bits / 8)..];
                int shift = (index & 1) * 4;
                if (write) EncodeColor(span, shift, pixels[pos]);
                else pixels[pos] = DecodeColor(span, shift);
            }
        }
    }

    private int DecodeColor(ReadOnlySpan<byte> span, int shift)
    {
        int v = Bits >= 16 ? ReadUInt16LittleEndian(span) : span[0];
        return codec switch
        {
            EncodingId.RGBA8 => Argb(span[0], span[3], span[2], span[1]),
            EncodingId.RGB8 => Argb(255, span[2], span[1], span[0]),
            EncodingId.RGBA5551 => Argb((v & 1) * 255, Five(v >> 11), Five(v >> 6), Five(v >> 1)),
            EncodingId.RGB565 => Argb(255, Five(v >> 11), ((v >> 5 & 63) * 255 + 31) / 63, Five(v)),
            EncodingId.RGBA4 => Argb((v & 15) * 17, (v >> 12) * 17, (v >> 8 & 15) * 17, (v >> 4 & 15) * 17),
            EncodingId.LA8 => Gray(span[1], span[0]),
            EncodingId.HiLo8 => Argb(255, span[1], span[0], 0),
            EncodingId.L8 => Gray(v),
            EncodingId.A8 => Gray(255, v),
            EncodingId.LA4 => Gray((v >> 4) * 17, (v & 15) * 17),
            EncodingId.L4 => Gray((v >> shift & 15) * 17),
            EncodingId.A4 => Gray(255, (v >> shift & 15) * 17),
            _ => throw new InvalidDataException("Unsupported texture format."),
        };
    }

    private static int Nibble(int c) => (c + 8) / 17;

    private void EncodeColor(Span<byte> data, int shift, int c)
    {
        int a = c >>> 24, r = c >> 16 & 255, g = c >> 8 & 255, b = c & 255;
        int l = (77 * r + 150 * g + 29 * b + 128) >> 8;
        switch (codec)
        {
            case EncodingId.RGBA8:
                WriteUInt32LittleEndian(data, BitOperations.RotateLeft((uint)c, 8)); break;
            case EncodingId.RGB8:
                data[0] = (byte)b; data[1] = (byte)g; data[2] = (byte)r; break;
            case EncodingId.RGBA5551:
                WriteUInt16LittleEndian(data, (ushort)((r >> 3) << 11 | (g >> 3) << 6 | (b >> 3) << 1 | a >> 7)); break;
            case EncodingId.RGB565:
                WriteUInt16LittleEndian(data, (ushort)((r >> 3) << 11 | (g >> 2) << 5 | b >> 3)); break;
            case EncodingId.RGBA4:
                WriteUInt16LittleEndian(data, (ushort)(Nibble(r) << 12 | Nibble(g) << 8 | Nibble(b) << 4 | Nibble(a))); break;
            case EncodingId.LA8: data[0] = (byte)a; data[1] = (byte)l; break;
            case EncodingId.HiLo8: data[0] = (byte)g; data[1] = (byte)r; break;
            case EncodingId.L8: data[0] = (byte)l; break;
            case EncodingId.A8: data[0] = (byte)a; break;
            case EncodingId.LA4: data[0] = (byte)(Nibble(l) << 4 | Nibble(a)); break;
            case EncodingId.L4:
            case EncodingId.A4:
                int nibble = Nibble(codec == EncodingId.L4 ? l : a);
                data[0] = (byte)((data[0] & ~(15 << shift)) | nibble << shift);
                break;
        }
    }

    // ETC1 stores a two-bit palette selection in two separate bitplanes per 4x4 block.
    // On 3DS the color word is little-endian, with optional alpha nibbles before it.
    private static ReadOnlySpan<int> Magnitudes => [2, 8, 5, 17, 9, 29, 13, 42, 18, 60, 24, 80, 33, 106, 47, 183];
    private static int Clamp(int n) => Math.Clamp(n, 0, 255);
    private static int Basis(int pair, int half, bool differential)
    {
        pair &= 255;
        if (!differential)
            return (pair >> (4 - half * 4) & 15) * 17;
        int delta = (pair << 29) >> 29;
        return Five((pair >> 3) + half * delta);
    }

    private static int ReadEtcColor(ulong word, int pos, int a)
    {
        int head = (int)(word >> 32);
        bool differential = (head & 2) != 0;
        int half = (head & 1) == 0 ? pos >> 3 : pos >> 1 & 1;
        int table = head >> (5 - 3 * half) & 7;
        int mod = Magnitudes[table * 2 + ((int)(word >> pos) & 1)];
        if ((word & (1UL << (16 + pos))) != 0) mod = -mod;
        return Argb(a, Clamp(Basis(head >> 24, half, differential) + mod),
            Clamp(Basis(head >> 16, half, differential) + mod),
            Clamp(Basis(head >> 8, half, differential) + mod));
    }

    private static void Etc(Span<byte> bytes, int[] pixels, int origin, int stride, bool write)
    {
        ulong alpha = bytes.Length == 16 ? ReadUInt64LittleEndian(bytes) : ulong.MaxValue;
        ulong colors = ReadUInt64LittleEndian(bytes[^8..]);
        Span<int> block = stackalloc int[16];
        ulong newAlpha = 0;
        int changed = 0;
        for (int p = 0; p < 16; p++)
        {
            int idx = origin + (p & 3) * stride + p / 4;
            int old = ReadEtcColor(colors, p, ((int)(alpha >> (p * 4)) & 15) * 17);
            if (!write)
            {
                pixels[idx] = old;
                continue;
            }
            block[p] = pixels[idx];
            newAlpha |= (ulong)Nibble(block[p] >>> 24) << (4 * p);
            changed |= old ^ block[p];
        }
        if (!write) return;
        if (bytes.Length == 16) WriteUInt64LittleEndian(bytes, newAlpha);
        // Don't re-compress unchanged blocks, including when only the alpha channel was edited.
        if ((changed & 0x00ffffff) == 0) return;

        int best = int.MaxValue;
        for (int flip = 0; flip <= 1; flip++)
        {
            var first = Fit(block, flip, 0);
            var second = Fit(block, flip, 1);
            if (first.Error + second.Error >= best) continue;
            best = first.Error + second.Error;
            colors = first.Word | second.Word | (ulong)flip << 32;
        }
        WriteUInt64LittleEndian(bytes[^8..], colors);
    }

    private static int Square(int x) => x * x;

    // Fit individual-mode bases in both orientations. Each half selects its own
    // modifier table and eight palette entries by minimizing RGB squared error.
    private static (ulong Word, int Error) Fit(ReadOnlySpan<int> block, int flip, int half)
    {
        int r = 0, g = 0, b = 0;
        Span<int> indices = stackalloc int[8];
        for (int i = 0; i < 8; i++)
        {
            int p = flip == 0 ? half * 8 + i : half * 2 + (i / 2) * 4 + i % 2;
            indices[i] = p;
            r += block[p] >> 16 & 255;
            g += block[p] >> 8 & 255;
            b += block[p] & 255;
        }
        int best = int.MaxValue;
        ulong word = 0;
        for (int bias = -5; bias <= 5; bias += 5)
        {
            int qr = Nibble(Clamp((r + 4) / 8 + bias));
            int qg = Nibble(Clamp((g + 4) / 8 + bias));
            int qb = Nibble(Clamp((b + 4) / 8 + bias));
            for (int table = 0; table < 8; table++)
            {
                int error = 0;
                ulong bits = 0;
                foreach (int p in indices)
                {
                    int color = block[p];
                    int min = int.MaxValue, selector = 0;
                    for (int s = 0; s < 4; s++)
                    {
                        int d = Magnitudes[table * 2 + (s & 1)] * (s < 2 ? 1 : -1);
                        int score = Square(Clamp(qr * 17 + d) - (color >> 16 & 255))
                                  + Square(Clamp(qg * 17 + d) - (color >> 8 & 255))
                                  + Square(Clamp(qb * 17 + d) - (color & 255));
                        if (score >= min) continue;
                        min = score;
                        selector = s;
                    }
                    error += min;
                    if (error >= best) break;
                    bits |= ((uint)(selector & 1) | (uint)(selector >> 1) << 16) << p;
                }
                if (error >= best) continue;
                best = error;
                word = bits | (ulong)(qr << 16 | qg << 8 | qb) << (44 - half * 4)
                            | (ulong)table << (37 - half * 3);
            }
        }
        return (word, best);
    }
}
