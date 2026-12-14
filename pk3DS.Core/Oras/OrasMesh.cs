using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace pk3DS.Core.Oras;

/// <summary>
/// Skinnable triangle geometry, in BCH coordinates (+Y up, UV origin at lower left).
/// Format references: gdkchan's Ohana3DS-Rebirth BCH/PICA200 readers and SPICA H3D.
/// </summary>
public sealed class OrasMesh
{
    public Vector3[] Positions { get; init; } = [];
    public Vector2[] UV { get; init; } = [];
    public int[] Indices { get; init; } = [];
    public string Texture { get; init; } = "";

    internal OrasSkin Skin { get; init; }
    public string[] BoneNames => Skin == null ? [] : Array.ConvertAll(Skin.Skeleton.Bones, bone => bone.Name);

    public string ModelName { get; init; } = "";
    public string NodeName { get; init; } = "";
    private Sampler Diffuse { get; init; } = Sampler.Default;
    private Sampler Mask { get; init; } = Sampler.Default;

    public bool IsShadow => ModelName.EndsWith("_shadow", StringComparison.OrdinalIgnoreCase);
    public bool IsVine => NodeName.EndsWith("_LTutaSkin", StringComparison.OrdinalIgnoreCase) ||
                          NodeName.EndsWith("_RTutaSkin", StringComparison.OrdinalIgnoreCase);

    private readonly record struct Sampler(string Name, Matrix3x2 Transform, int WrapU, int WrapV)
    {
        public static readonly Sampler Default = new("", Matrix3x2.Identity, 2, 2);

        public Vector2[] Apply(Vector2[] uv)
        {
            if (Transform.IsIdentity)
                return uv;
            var matrix = Transform;
            return Array.ConvertAll(uv, v => Vector2.Transform(v, matrix));
        }
    }

    private readonly record struct Material(Sampler Diffuse, Sampler Mask);

    /// <summary>Bind BCH samplers to a palette without changing UVs in the decoded model.</summary>
    public static OrasRasterizer.Surface[] Bind(OrasMesh[] meshes, OrasTexture[] textures)
    {
        var byName = new Dictionary<string, OrasTexture>(StringComparer.OrdinalIgnoreCase);
        foreach (var tex in textures)
            if (!string.IsNullOrWhiteSpace(tex.Name))
                byName.TryAdd(tex.Name, tex);

        var result = new OrasRasterizer.Surface[meshes.Length];
        for (int i = 0; i < meshes.Length; i++)
        {
            var mesh = meshes[i];
            var diffuse = mesh.Diffuse;
            if (!byName.TryGetValue(mesh.Texture, out var tex) &&
                !byName.TryGetValue(mesh.Texture + "Id", out tex) && textures.Length == 1 && !mesh.IsShadow)
                tex = textures[0];
            var sampler = mesh.Mask;
            OrasRasterizer.Mask mask = default;
            if (sampler.Name.Length != 0 && byName.TryGetValue(sampler.Name, out var alpha))
                mask = new(sampler.Apply(mesh.UV), alpha.Pixels, alpha.Width, alpha.Height, sampler.WrapU, sampler.WrapV);
            result[i] = new(mesh.Positions, diffuse.Apply(mesh.UV), mesh.Indices,
                tex?.Pixels, tex?.Width ?? 0, tex?.Height ?? 0, diffuse.WrapU, diffuse.WrapV, mask);
        }
        return result;
    }

    /// <summary>Decode a raw ORAS BCH. A texture or animation BCH has no meshes.</summary>
    public static OrasMesh[] Decode(byte[] bch) => new Reader(bch).Decode();

    /// <summary>Export the decoded bind pose with UVs, one OBJ object per draw group.</summary>
    public static void ExportObj(string path, OrasMesh[] meshes)
    {
        ArgumentNullException.ThrowIfNull(meshes);
        if (meshes.Length == 0)
            throw new InvalidDataException("No triangles to export.");
        foreach (var mesh in meshes)
        {
            if (mesh.UV.Length != mesh.Positions.Length || mesh.Indices.Length == 0 ||
                mesh.Indices.Length % 3 != 0 || Array.Exists(mesh.Indices, i => (uint)i >= mesh.Positions.Length))
                throw new InvalidDataException("Invalid OBJ geometry.");
        }

        using var writer = new StreamWriter(path);
        writer.WriteLine("# pk3DS ORAS bind pose, Y up");
        int first = 1;
        for (int group = 0; group < meshes.Length; group++)
        {
            var mesh = meshes[group];
            writer.WriteLine(FormattableString.Invariant($"o Mesh_{group + 1:D3}"));
            foreach (var v in mesh.Skin?.Bind ?? mesh.Positions)
                writer.WriteLine(FormattableString.Invariant($"v {v.X:R} {v.Y:R} {v.Z:R}"));
            foreach (var uv in mesh.UV)
                writer.WriteLine(FormattableString.Invariant($"vt {uv.X:R} {uv.Y:R}"));
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                int a = first + mesh.Indices[i];
                int b = first + mesh.Indices[i + 1];
                int c = first + mesh.Indices[i + 2];
                writer.WriteLine(FormattableString.Invariant($"f {a}/{a} {b}/{b} {c}/{c}"));
            }
            first += mesh.Positions.Length;
        }
    }

    private readonly record struct Section(int Start, int Length)
    {
        public int At(uint offset, int size)
        {
            if (size < 0 || offset > Length || size > Length - (int)offset)
                throw new InvalidDataException("BCH field points outside its section.");
            return Start + (int)offset;
        }
    }

    private readonly record struct Field(int Offset, int Type, int Count)
    {
        public int Size => Type switch { 2 => 2, 3 => 4, _ => 1 };
    }

    private sealed class Reader
    {
        private readonly byte[] data;
        private readonly Section main, strings, gpu, raw, extended;
        private readonly Dictionary<int, int> relocations = [];
        // Limits apply across the entire file, even when tables reference the same commands.
        private int wordsLeft = 1_000_000;
        private int indicesLeft = 1_500_000;
        private int drawsLeft = 4096;

        public Reader(byte[] bch)
        {
            if (bch is not { Length: >= 0x44 and <= 0x8000000 } ||
                !bch.AsSpan(0, 4).SequenceEqual("BCH\0"u8) || bch[4] != 0x21)
                throw new InvalidDataException("Expected an ORAS BCH (compatibility 0x21).");
            data = bch;
            main = GetSection(0);
            strings = GetSection(1);
            gpu = GetSection(2);
            raw = GetSection(3);
            extended = GetSection(4);
            Section reloc = GetSection(5);
            if ((reloc.Length & 3) != 0 || reloc.Length > 4_000_000)
                throw new InvalidDataException("Invalid BCH relocation table.");
            for (int i = 0; i < reloc.Length; i += 4)
            {
                uint entry = U32(reloc.Start + i);
                int kind = (int)(entry >> 25);
                // Only GPU pointers need relocation information: their target section
                // and index width are not encoded in the command's parameter itself.
                if (kind is 0x26 or 0x27 or 0x28 or 0x2B or 0x2C or 0x2D)
                    relocations[gpu.At((entry & 0x1FFFFFF) * 4, 4)] = kind;
            }
        }

        private Section GetSection(int n)
        {
            uint offset = U32(8 + n * 4);
            int size = (int)U32(32 + n * 4);
            return new Section(new Section(0, data.Length).At(offset, size), size);
        }

        private uint U32(int p) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
        private ushort U16(int p) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p));
        private float F32(int p) => BitConverter.UInt32BitsToSingle(U32(p));
        private Vector3 XYZ(int p) => new(F32(p), F32(p + 4), F32(p + 8));

        private (int Start, int Count) Table(int p, int stride, int limit)
        {
            uint count = U32(p + 4);
            if (count > limit)
                throw new InvalidDataException("BCH table is too large for preview.");
            return (main.At(U32(p), (int)count * stride), (int)count);
        }

        public OrasMesh[] Decode()
        {
            List<OrasMesh> result = [];
            var (models, count) = Table(main.At(0, 8), 4, 32);
            for (int i = 0; i < count; i++)
            {
                int model = main.At(U32(models + 4 * i), 0x90);
                string modelName = Name(U32(model + 0x84));
                var cache = new Dictionary<int, Material>();
                var (materials, materialCount) = Table(model + 0x34, 0x2C, 1024);
                var (meshes, meshCount) = Table(model + 0x40, 0x38, 1024);
                var bones = BindPose(model);
                uint nodes = U32(model + 0x80);
                if (nodes > 65536)
                    throw new InvalidDataException("Too many BCH mesh nodes.");
                int visible = main.At(U32(model + 0x7C), (int)((nodes + 7) / 8));
                for (int j = 0; j < meshCount; j++)
                {
                    int mesh = meshes + 0x38 * j;
                    int node = U16(mesh + 4);
                    if ((data[mesh + 2] & 1) != 0) // silhouette pass
                        continue;
                    if (node < nodes && (data[visible + node / 8] & (1 << (node % 8))) == 0)
                        continue;
                    int id = U16(mesh);
                    if (!cache.TryGetValue(id, out var material))
                    {
                        material = id < materialCount ? ReadMaterial(materials + id * 0x2C)
                            : new Material(Sampler.Default, Sampler.Default);
                        cache.Add(id, material);
                    }
                    string nodeName = NodeName(model, node);
                    var (groups, groupCount) = Table(mesh + 0x10, 0x34, drawsLeft);
                    if (groupCount == 0)
                        throw new InvalidDataException("This mesh does not contain indexed BCH draw groups.");
                    drawsLeft -= groupCount;
                    var layout = Commands(mesh + 8);
                    var fields = Layout(layout);
                    for (int g = 0; g < groupCount; g++)
                        result.Add(Draw(groups + 0x34 * g, layout, fields, material, modelName, nodeName, bones));
                }
            }
            return result.ToArray();
        }

        private string NodeName(int model, int node)
        {
            // The Patricia tree starts with a sentinel, then one 12-byte record per node.
            uint tree = U32(model + 0x8C);
            if (tree == 0 || node >= U32(model + 0x88))
                return "";
            int root = main.At(tree, (node + 2) * 12);
            return Name(U32(root + 20 + node * 12));
        }

        private Material ReadMaterial(int material)
        {
            uint parameters = U32(material), mappers = U32(material + 0x18);
            Sampler ReadSampler(int unit)
            {
                string name = Name(U32(material + 0x1C + unit * 4));
                var matrix = Matrix3x2.Identity;
                int wrapU = 2, wrapV = 2;
                if (parameters != 0)
                    matrix = Transform(main.At(parameters, 0x24 + unit * 24) + 0x0C + unit * 24);
                if (mappers != 0)
                {
                    int mapper = main.At(mappers, unit * 16 + 3) + unit * 16;
                    wrapU = data[mapper + 1];
                    wrapV = data[mapper + 2];
                }
                return new(name, matrix, wrapU, wrapV);
            }

            var diffuse = ReadSampler(0);
            var mask = Sampler.Default;
            if (parameters != 0 && U32(material + 0x24) != 0)
            {
                // Some iris materials use the eyelid texture's alpha as an aperture.
                // Only enable this approximation for stage 3 alpha = tex1.a * tex2.a.
                var fs = Commands(main.At(parameters, 0xD0) + 0xC8).Values;
                if (((fs[0xD8] >> 16) & 0xFF) is 0x54 or 0x45 &&
                    ((fs[0xDA] >> 16) & 15) == 1 && (fs[0xD9] & 0x77000) == 0)
                    mask = ReadSampler(2);
            }
            return new(diffuse, mask);
        }

        private Matrix3x2 Transform(int coord)
        {
            if ((data[coord] & 1) == 0)
                return Matrix3x2.Identity;
            float sx = F32(coord + 4), sy = F32(coord + 8), angle = F32(coord + 12);
            float tx = F32(coord + 16), ty = F32(coord + 20);
            if (!float.IsFinite(sx) || !float.IsFinite(sy) || !float.IsFinite(angle) ||
                !float.IsFinite(tx) || !float.IsFinite(ty))
                throw new InvalidDataException("Invalid BCH texture transform.");
            var (sin, cos) = MathF.SinCos(angle);
            // The three DCC conventions use different pivots and translation order.
            var offset = data[coord + 1] switch
            {
                0 => new Vector2(sx * ((1 + sin - cos) * .5f - tx), sy * ((1 - sin - cos) * .5f - ty)),
                1 => new Vector2(-sx * (cos * tx + sin * ty), sy * (sin * tx - cos * ty)),
                2 => new Vector2(.5f - sx * (cos * (tx + .5f) + sin * (ty - .5f)),
                                 .5f + sy * (sin * (tx + .5f) + cos * (ty - .5f))),
                _ => Vector2.Zero,
            };
            return new(sx * cos, sy * sin, -sx * sin, sy * cos, offset.X, offset.Y);
        }

        private string Name(uint offset)
        {
            if (strings.Length == 0)
                return "";
            int start = strings.At(offset, 1);
            int length = Math.Min(512, strings.Start + strings.Length - start);
            int end = Array.IndexOf(data, (byte)0, start, length);
            if (end < 0)
                throw new InvalidDataException("Unterminated BCH name.");
            return Encoding.UTF8.GetString(data, start, end - start);
        }

        private OrasSkeleton BindPose(int model)
        {
            var (skeleton, count) = Table(model + 0x70, 0x64, 512);
            var bones = new OrasBone[count];
            var order = new int[count];
            int next = 0;
            var state = new byte[count];
            for (int i = 0; i < count; i++)
                Resolve(i);
            return new OrasSkeleton(bones, order);

            void Resolve(int index)
            {
                if ((uint)index >= count || state[index] == 1)
                    throw new InvalidDataException("Invalid BCH bone hierarchy.");
                if (state[index] == 2)
                    return;
                state[index] = 1;
                int bone = skeleton + index * 0x64;
                int parent = (short)U16(bone + 4);
                if (parent != -1) Resolve(parent);
                bool compensate = (U32(bone) & (1 << 22)) != 0;
                var parentScale = compensate && parent >= 0 ? bones[parent].Scale : Vector3.One;
                var scale = XYZ(bone + 8);
                var euler = XYZ(bone + 20);
                var translation = XYZ(bone + 32);
                var local = OrasBone.Local(scale, OrasBone.Rotate(euler), translation, parentScale);
                var world = parent < 0 ? local : local * bones[parent].BindWorld;
                if (!float.IsFinite(world.GetDeterminant()) || !float.IsFinite(world.Translation.LengthSquared()))
                    throw new InvalidDataException("Non-finite BCH bone.");
                // BCH stores each inverse bind transform as three rows of four floats.
                int p = bone + 0x2C;
                var inverse = new Matrix4x4(
                    F32(p), F32(p + 16), F32(p + 32), 0,
                    F32(p + 4), F32(p + 20), F32(p + 36), 0,
                    F32(p + 8), F32(p + 24), F32(p + 40), 0,
                    F32(p + 12), F32(p + 28), F32(p + 44), 1);
                float det = inverse.GetDeterminant();
                if (!float.IsFinite(det) || !float.IsFinite(inverse.Translation.LengthSquared()))
                    throw new InvalidDataException("Non-finite BCH inverse bind matrix.");
                if (det == 0 && !Matrix4x4.Invert(world, out inverse))
                    inverse = Matrix4x4.Identity;
                bones[index] = new OrasBone(Name(U32(bone + 0x5C)), parent, compensate,
                    scale, euler, translation, world, inverse);
                order[next++] = index;
                state[index] = 2;
            }
        }

        // PICA200 register writes: one value, one header, then zero or more
        // additional values (either a repeated register or consecutive registers).
        private sealed class Registers
        {
            public readonly uint[] Values = new uint[0x2C0];
            public readonly Vector4[] Fixed = new Vector4[12];
            public int AddressWord = -1;
            public int Stride => (int)(Values[0x205] >> 16) & 255;
            public Vector3 Offset;
            public float PositionScale = 1;
            public float TexScale = 1;

            public ulong Pair(int n) => Values[n] | ((ulong)Values[n + 1] << 32);
        }

        private Registers Commands(int p)
        {
            uint words = U32(p + 4);
            if (words > wordsLeft)
                throw new InvalidDataException("Too many GPU commands.");
            wordsLeft -= (int)words;
            int size = (int)words * 4;
            int start = gpu.At(U32(p), size);
            var r = new Registers();
            int uniform = -1, fixedSlot = -1;
            for (int offset = 0; offset < size;)
            {
                if (size - offset < 8)
                    throw new InvalidDataException("Truncated PICA command header.");
                int cmd = start + offset;
                uint header = U32(cmd + 4);
                int reg = (int)(header & 0xFFFF);
                if (reg == 0x23D)
                    break;
                int more = (int)((header >> 20) & 0x7FF);
                offset += 8 + 4 * more;
                if (offset > size)
                    throw new InvalidDataException("Truncated PICA parameters.");
                offset += offset & 4;
                for (int n = 0; n <= more; n++)
                {
                    int word = n == 0 ? cmd : cmd + (n + 1) * 4;
                    uint value = U32(word);
                    int id = (header & 0x80000000) == 0 ? reg : reg + n;
                    if (id < r.Values.Length)
                        r.Values[id] = value;
                    if (id is 0x203 or 0x227)
                        r.AddressWord = word;
                    if (id == 0x232) fixedSlot = (int)value;
                    if (id == 0x235 && (uint)fixedSlot < r.Fixed.Length)
                    {
                        uint a = r.Values[0x233], b = r.Values[0x234];
                        r.Fixed[fixedSlot] = new Vector4(Float24(value), Float24((value >> 24) | (b << 8)),
                            Float24((b >> 16) | (a << 16)), Float24(a >> 8));
                    }
                    if (id == 0x2C0)
                        uniform = (int)(value & 255) * 4;
                    else if (id is >= 0x2C1 and <= 0x2C8 && uniform >= 0)
                    {
                        // ORAS sends float32 uniforms in W, Z, Y, X order.
                        float v = BitConverter.UInt32BitsToSingle(value);
                        switch (uniform++)
                        {
                            case 25: r.Offset.Z = v; break;
                            case 26: r.Offset.Y = v; break;
                            case 27: r.Offset.X = v; break;
                            case 31: r.PositionScale = v; break;
                            case 35: r.TexScale = v; break;
                        }
                    }
                }
            }
            return r;
        }

        private static float Float24(uint bits)
        {
            uint magnitude = bits & 0x7FFFFF;
            if (magnitude == 0) return 0;
            return BitConverter.UInt32BitsToSingle(((bits & 0x800000) << 8) | ((magnitude + 0x400000) << 7));
        }

        private static Field[] Layout(Registers r)
        {
            ulong formats = r.Pair(0x201);
            ulong order = r.Pair(0x204);
            ulong names = r.Pair(0x2BB);
            int count = (int)(order >> 60);
            if (count is < 1 or > 12)
                throw new InvalidDataException("Unsupported BCH vertex layout.");
            var fields = new Field[16];
            int offset = 0;
            for (int i = 0; i < count; i++)
            {
                int id = (int)(order >> (i * 4)) & 15;
                if (id >= 12)
                {
                    offset += (id - 11) * 4; // padding slots
                    continue;
                }
                int name = (int)(names >> (id * 4)) & 15;
                int format = (int)(formats >> (id * 4)) & 15;
                int type = format & 3;
                if (type >= 2)
                    offset += offset & 1;
                var field = new Field(offset, type, (format >> 2) + 1);
                fields[name] = field;
                offset += field.Size * field.Count;
            }
            if (offset > r.Stride || fields[0].Count < 3)
                throw new InvalidDataException("Invalid BCH vertex stride or position field.");
            return fields;
        }

        private float Component(Field f, int vertex, int component)
        {
            int p = vertex + f.Offset + f.Size * component;
            return f.Type switch
            {
                0 => (sbyte)data[p],
                1 => data[p],
                2 => (short)U16(p),
                _ => F32(p),
            };
        }

        private static Vector4 FixedAttribute(Registers r, int name, Vector4 fallback)
        {
            ulong flags = r.Pair(0x201) >> 48;
            ulong permutation = r.Pair(0x2BB);
            for (int slot = 0; slot < r.Fixed.Length; slot++)
                if ((flags & (1UL << slot)) != 0 && (int)((permutation >> (4 * slot)) & 15) == name)
                    return r.Fixed[slot];
            return fallback;
        }

        private OrasWeights ReadWeights(int vertex, Field[] fields, int group, int count,
            int skeletonSize, bool smooth, Vector4 fixedIndices, Vector4 fixedWeights)
        {
            Span<ushort> bones = stackalloc ushort[4];
            bones.Clear();
            Vector4 weights = default;
            int slots = fields[7].Count == 0 ? fields[8].Count : fields[7].Count;
            // W on two fixed attributes is padding, but four streamed weights may
            // still select four different indices from one fixed index vector.
            if (slots == 0) slots = 3;
            if (!smooth || count == 1) slots = 1;
            float total = 0;
            for (int i = 0; i < slots; i++)
            {
                // The same weight scale applies to all components. Normalize their sum
                // to support packed bytes, fixed PICA attributes and floating values.
                float w = !smooth ? 1 : fields[8].Count == 0 ? fixedWeights[i]
                    : i < fields[8].Count ? Component(fields[8], vertex, i) : 0;
                if (!float.IsFinite(w) || w < 0)
                    throw new InvalidDataException("Invalid BCH vertex weight.");
                if (w == 0) continue;
                float slot = fields[7].Count == 0 ? fixedIndices[i] : Component(fields[7], vertex, i);
                if (!(slot >= 0 && slot < count && slot == (int)slot))
                    throw new InvalidDataException("Invalid BCH bone palette slot.");
                ushort bone = U16(group + 4 + 2 * (int)slot);
                if (bone >= skeletonSize)
                    throw new InvalidDataException("Invalid BCH bone index.");
                bones[i] = bone;
                weights[i] = w;
                total += w;
            }
            if (total == 0 || !float.IsFinite(total))
                throw new InvalidDataException("Empty or invalid BCH skin weights.");
            return new OrasWeights(bones[0], bones[1], bones[2], bones[3], weights / total);
        }

        private OrasMesh Draw(int group, Registers r, Field[] fields, Material material,
            string modelName, string nodeName, OrasSkeleton skeleton)
        {
            var draw = Commands(group + 0x2C);
            int boneCount = U16(group + 2);
            if (boneCount > 20 || draw.AddressWord < 0 || r.AddressWord < 0)
                throw new InvalidDataException("Invalid BCH bone palette or buffer pointer.");
            int vertexKind = relocations.GetValueOrDefault(r.AddressWord);
            int indexKind = relocations.GetValueOrDefault(draw.AddressWord);
            Section vertices = vertexKind == 0x2B ? extended : raw;
            Section indices = indexKind is 0x2C or 0x2D ? extended : raw;
            uint pointer = draw.Values[0x227];
            int width = indexKind is 0x27 or 0x2C || (pointer >> 31) != 0 ? 2 : 1;
            uint count = draw.Values[0x228];
            if (count > indicesLeft || count % 3 != 0 || count == 0 || (draw.Values[0x25E] & 0x300) != 0)
                throw new InvalidDataException("Expected a bounded list of indexed BCH triangles.");
            indicesLeft -= (int)count;
            int source = indices.At(pointer & 0x7FFFFFFF, (int)count * width);
            var positions = new List<Vector3>();
            bool smooth = data[group] == 1;
            var weights = new List<OrasWeights>();
            var localPositions = new List<Vector3>();
            var fixedIndices = FixedAttribute(r, 7, Vector4.Zero);
            var fixedWeights = FixedAttribute(r, 8, Vector4.UnitX);
            var uv = new List<Vector2>();
            var indicesOut = new int[count];
            // Groups can share vertex indices but use different local bone palettes.
            var remap = new Dictionary<int, int>();
            for (int i = 0; i < count; i++)
            {
                int idx = width == 1 ? data[source + i] : U16(source + i * 2);
                if (!remap.TryGetValue(idx, out int local))
                {
                    local = positions.Count;
                    remap.Add(idx, local);
                    uint address = r.Values[0x203];
                    if (address > vertices.Length)
                        throw new InvalidDataException("BCH vertex offset is out of range.");
                    int vertex = vertices.At(address + (uint)(idx * r.Stride), r.Stride);
                    float Read(int field, int component) => Component(fields[field], vertex, component);
                    Vector3 position = new Vector3(Read(0, 0), Read(0, 1), Read(0, 2)) * r.PositionScale + r.Offset;
                    Vector2 texCoord = fields[4].Count < 2 ? default : new Vector2(Read(4, 0), Read(4, 1)) * r.TexScale;
                    if (boneCount > 0)
                    {
                        var skin = ReadWeights(vertex, fields, group, boneCount, skeleton.Bones.Length,
                            smooth, fixedIndices, fixedWeights);
                        weights.Add(skin);
                        if (!smooth)
                        {
                            localPositions.Add(position);
                            position = Vector3.Transform(position, skeleton.Bones[skin.A].BindWorld);
                        }
                    }
                    if (!float.IsFinite(position.LengthSquared()) || !float.IsFinite(texCoord.LengthSquared()))
                        throw new InvalidDataException("Non-finite BCH vertex.");
                    positions.Add(position);
                    uv.Add(texCoord);
                }
                indicesOut[i] = local;
            }
            var bind = positions.ToArray();
            var binding = boneCount == 0 ? null :
                new OrasSkin(skeleton, smooth, bind, smooth ? bind : localPositions.ToArray(), weights.ToArray());
            return new OrasMesh
            {
                Skin = binding, Positions = binding == null ? bind : (Vector3[])bind.Clone(), UV = uv.ToArray(), Indices = indicesOut,
                ModelName = modelName, NodeName = nodeName, Texture = material.Diffuse.Name,
                Diffuse = material.Diffuse, Mask = material.Mask,
            };
        }
    }
}
