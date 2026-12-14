using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace pk3DS.Core.Oras;

internal sealed record OrasSkeleton(OrasBone[] Bones, int[] Order);

internal sealed record OrasBone(string Name, int Parent, bool Compensate, Vector3 Scale, Vector3 Euler,
    Vector3 Translation, Matrix4x4 BindWorld, Matrix4x4 InverseBind)
{
    public Quaternion Rotation { get; } = Quaternion.CreateFromRotationMatrix(Rotate(Euler));

    public static Matrix4x4 Rotate(Vector3 euler) => Matrix4x4.CreateRotationX(euler.X)
        * Matrix4x4.CreateRotationY(euler.Y) * Matrix4x4.CreateRotationZ(euler.Z);

    // Segment compensation cancels a parent's local scale on the child's axes.
    // The joint offset still follows the parent's scale. A collapsed axis stays finite.
    public static Matrix4x4 Local(Vector3 scale, Matrix4x4 rotation, Vector3 translation, Vector3 parentScale)
    {
        Matrix4x4 result = Matrix4x4.CreateScale(scale) * rotation;
        if (parentScale != Vector3.One)
            result *= Matrix4x4.CreateScale(Reciprocal(parentScale.X), Reciprocal(parentScale.Y), Reciprocal(parentScale.Z));
        result.Translation = translation;
        return result;

        static float Reciprocal(float value) => MathF.Abs(value) < 1e-8f ? 1 : 1 / value;
    }
}

internal sealed record OrasSkin(OrasSkeleton Skeleton, bool Smooth, Vector3[] Bind, Vector3[] Source, OrasWeights[] Weights);

// Palette indices have already been converted to absolute skeleton indices.
internal readonly record struct OrasWeights(ushort A, ushort B, ushort C, ushort D, Vector4 Weight)
{
    public Vector3 Transform(Vector3 p, Matrix4x4[] matrices)
    {
        Vector3 result = Vector3.Transform(p, matrices[A]) * Weight.X;
        if (Weight.Y != 0) result += Vector3.Transform(p, matrices[B]) * Weight.Y;
        if (Weight.Z != 0) result += Vector3.Transform(p, matrices[C]) * Weight.Z;
        if (Weight.W != 0) result += Vector3.Transform(p, matrices[D]) * Weight.W;
        return result;
    }
}

/// <summary>Samples named skeletal tracks and updates the existing viewport buffers in place.</summary>
public sealed class OrasPose
{
    private readonly OrasMotion motion;
    private readonly List<Binding> bindings = [];

    /// <summary>Number of distinct motion tracks resolved across all supplied skeletons.</summary>
    public int MatchedBones { get; }

    public OrasPose(OrasMesh[] meshes, OrasMotion motion)
    {
        ArgumentNullException.ThrowIfNull(meshes);
        ArgumentNullException.ThrowIfNull(motion);
        this.motion = motion;
        var tracks = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < motion.Bones.Length; i++)
            if (!string.IsNullOrEmpty(motion.Bones[i]))
                tracks.TryAdd(motion.Bones[i], i);

        var matched = new HashSet<int>();
        var models = new Dictionary<OrasSkeleton, Binding>();
        foreach (var mesh in meshes)
        {
            if (mesh.Skin is not { } skin)
                continue;
            if (!models.TryGetValue(skin.Skeleton, out var binding))
            {
                binding = new Binding(skin.Skeleton);
                models.Add(skin.Skeleton, binding);
                bindings.Add(binding);
                for (int i = 0; i < binding.Track.Length; i++)
                {
                    int id = tracks.GetValueOrDefault(skin.Skeleton.Bones[i].Name, -1);
                    binding.Track[i] = id;
                    if (id >= 0) matched.Add(id);
                }
            }
            binding.Meshes.Add(mesh);
        }
        MatchedBones = matched.Count;
    }

    /// <summary>Every seek starts from the file's bind transforms, even while scrubbing backwards.</summary>
    public void Apply(float frame)
    {
        if (!float.IsFinite(frame))
            throw new ArgumentOutOfRangeException(nameof(frame));
        try
        {
            foreach (var binding in bindings)
                binding.Update(motion, frame);
        }
        catch
        {
            Reset();
            throw;
        }
    }

    public void Reset()
    {
        foreach (var binding in bindings)
            binding.Reset();
    }

    private sealed class Binding(OrasSkeleton skeleton)
    {
        public readonly List<OrasMesh> Meshes = [];
        public readonly int[] Track = new int[skeleton.Bones.Length];
        private readonly Matrix4x4[] world = new Matrix4x4[skeleton.Bones.Length];
        private readonly Matrix4x4[] palette = new Matrix4x4[skeleton.Bones.Length];
        private readonly Vector3[] scales = new Vector3[skeleton.Bones.Length];

        public void Reset()
        {
            foreach (var mesh in Meshes)
                mesh.Skin.Bind.CopyTo(mesh.Positions, 0);
        }

        public void Update(OrasMotion motion, float frame)
        {
            bool atRest = true;
            foreach (int i in skeleton.Order)
            {
                var bone = skeleton.Bones[i];
                int track = Track[i];
                if (track >= 0 && motion.TrySampleWorld(track, frame, out var absolute))
                {
                    world[i] = absolute;
                    if (!Matrix4x4.Decompose(absolute, out scales[i], out _, out _))
                        scales[i] = bone.Scale;
                }
                else
                {
                    Vector3 scale = bone.Scale, translation = bone.Translation;
                    Quaternion rotation = bone.Rotation;
                    if (track >= 0)
                        motion.Sample(track, frame, ref scale, ref rotation, ref translation, bone.Euler);
                    if (!(rotation.LengthSquared() > 1e-12f) || !float.IsFinite(rotation.LengthSquared()) ||
                        !float.IsFinite(scale.LengthSquared()) || !float.IsFinite(translation.LengthSquared()))
                        throw new InvalidDataException("Invalid skeletal animation transform.");
                    scales[i] = scale;
                    int parent = bone.Parent;
                    var matrix = rotation == bone.Rotation ? OrasBone.Rotate(bone.Euler)
                        : Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation));
                    var compensate = parent >= 0 && bone.Compensate ? scales[parent] : Vector3.One;
                    var local = OrasBone.Local(scale, matrix, translation, compensate);
                    world[i] = parent < 0 ? local : local * world[parent];
                    if (track >= 0 && motion.WorldTranslations is { } flags && track < flags.Length && flags[track])
                        world[i].Translation = translation;
                }
                // Avoid tiny errors from quantized inverse bind matrices on unchanged joints.
                bool unchanged = world[i] == bone.BindWorld;
                atRest &= unchanged;
                palette[i] = unchanged ? Matrix4x4.Identity : bone.InverseBind * world[i];
            }

            if (atRest)
            {
                Reset();
                return;
            }
            foreach (var mesh in Meshes)
            {
                var skin = mesh.Skin;
                var matrices = skin.Smooth ? palette : world;
                for (int v = 0; v < mesh.Positions.Length; v++)
                {
                    var p = skin.Weights[v].Transform(skin.Source[v], matrices);
                    if (!float.IsFinite(p.LengthSquared()))
                        throw new InvalidDataException("Invalid animated vertex.");
                    mesh.Positions[v] = p;
                }
            }
        }
    }
}
