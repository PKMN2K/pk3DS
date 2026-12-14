using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace pk3DS.Core.Oras;

/// <summary>A single display instance. Pose changes never touch the archive bytes.</summary>
public sealed class OrasPlayback
{
    private readonly OrasMesh[] meshes;
    private readonly bool[] hidden;
    private OrasPose pose;
    public OrasMotion Motion { get; private set; }
    public OrasRasterizer Renderer { get; private set; }
    public float Frame { get; private set; }
    public int MatchedBones => pose?.MatchedBones ?? 0;
    public bool AtRest { get; private set; } = true;
    public float FitScale { get; private set; } = 1;
    public bool ShowShadow { get; set; }
    public bool ShowVines { get; set; }
    public int Triangles => meshes.Where((_, i) => !hidden[i]).Sum(m => m.Indices.Length / 3);

    public OrasPlayback(OrasMesh[] meshes, OrasTexture[] textures)
    {
        this.meshes = meshes;
        hidden = new bool[meshes.Length];
        SetTextures(textures);
    }

    public void SetTextures(OrasTexture[] textures)
    {
        // Measure from the same resting geometry for every palette, even mid-clip.
        pose?.Reset();
        for (int i = 0; i < meshes.Length; i++)
            hidden[i] = meshes[i].IsShadow || meshes[i].IsVine;
        if (!hidden.Contains(false))
            Array.Clear(hidden);
        Renderer = new OrasRasterizer(OrasMesh.Bind(meshes, textures), hidden);
        if (!AtRest)
            pose.Apply(Frame);
        UpdateVisibility();
    }

    public void UpdateVisibility()
    {
        for (int i = 0; i < meshes.Length; i++)
        {
            var mesh = meshes[i];
            bool? track = AtRest ? null : Motion.IsVisible(mesh.NodeName, Frame);
            hidden[i] = (mesh.IsShadow && !ShowShadow) ||
                (mesh.IsVine ? !(ShowVines || track == true) : track == false);
        }
    }

    public OrasMesh[] ExportMeshes() => meshes.Where(m => (!m.IsShadow || ShowShadow) &&
        (!m.IsVine || ShowVines)).ToArray();

    public void Select(OrasMotion motion)
    {
        Stop();
        Motion = null;
        FitScale = 1;
        pose = null;
        if (motion == null) return;
        if (!float.IsFinite(motion.Frames) || motion.Frames <= 0 || motion.Frames > 1_000_000)
            throw new InvalidDataException("The animation has no playable duration.");
        var next = new OrasPose(meshes, motion);
        if (next.MatchedBones == 0)
            throw new InvalidDataException("No animated bones match this model. Choose another clip.");
        Motion = motion;
        pose = next;
        try { FitScale = MeasureMotion(); }
        finally { Stop(); }
    }

    // Keep a fixed camera for the entire clip. Sample at most 90 intervals and
    // cap the total vertex work so clip selection remains responsive on large models.
    private float MeasureMotion()
    {
        if (Renderer.Radius <= 0) return 1;
        int count = Math.Max(1, meshes.Sum(m => m.Positions.Length));
        int steps = Math.Min((int)MathF.Ceiling(Motion.Frames), Math.Clamp(600_000 / count, 1, 90));
        float maxSquared = 0;
        for (int i = 0; i <= steps; i++)
        {
            Seek(Motion.Frames * i / steps);
            for (int j = 0; j < meshes.Length; j++)
            {
                if (hidden[j]) continue;
                foreach (var point in meshes[j].Positions)
                    maxSquared = Math.Max(maxSquared, Vector3.DistanceSquared(point, Renderer.Center));
            }
        }
        return maxSquared > 0 ? Math.Min(1, Renderer.Radius / MathF.Sqrt(maxSquared)) : 1;
    }

    public void Stop()
    {
        pose?.Reset();
        Frame = 0;
        AtRest = true;
        UpdateVisibility();
    }

    public void Seek(float frame)
    {
        if (pose == null) return;
        if (!float.IsFinite(frame)) throw new ArgumentOutOfRangeException(nameof(frame));
        Frame = Math.Clamp(frame, 0, Motion.Frames);
        pose.Apply(Frame);
        AtRest = false;
        UpdateVisibility();
    }

    /// <summary>Advance in real time. False signals a non-looping endpoint.</summary>
    public bool Advance(double seconds, float speed, bool loop)
    {
        if (pose == null) return false;
        double target = Frame + seconds * 30 * speed;
        bool playing = loop || target < Motion.Frames;
        Seek((float)(loop ? target % Motion.Frames : Math.Min(target, Motion.Frames)));
        return playing;
    }

    /// <summary>Native motion packs precede optional BCH material resources in a BS file.</summary>
    public static OrasMotion[] ReadClips(byte[] data)
    {
        if (data.Length == 0) return [];
        if (data.Length > 64 * 1024 * 1024)
            throw new InvalidDataException("The animation package exceeds 64 MiB.");
        if (!data.AsSpan().StartsWith("BCH"u8))
        {
            var pack = OrasGfMotion.Decode(data);
            if (pack.Length != 0)
                return pack;
        }
        List<OrasMotion> result = [];
        foreach (var section in OhanaPackage.Unpack(data))
        {
            result.AddRange(OrasMotion.Decode(section));
            if (result.Count > 4096)
                throw new InvalidDataException("Too many animation clips.");
        }
        return result.ToArray();
    }
}
