using System;
using System.Numerics;

namespace pk3DS.Core.Oras;

/// <summary>
/// Software preview of an ORAS model. Uses an orthographic camera, one diffuse
/// texture per mesh and alpha cutouts. This deliberately does not emulate PICA shaders.
/// </summary>
public sealed class OrasRasterizer
{
    // Some materials (e.g. irises) use a second UV transform and texture
    // alpha to cut a moving layer to the visible area of the underlying mesh.
    public readonly record struct Mask(Vector2[] UV, int[] Pixels, int Width, int Height,
        int WrapU = 2, int WrapV = 2);

    public readonly record struct Surface(Vector3[] Positions, Vector2[] UV, int[] Indices,
        int[] Pixels = null, int Width = 0, int Height = 0, int WrapU = 2, int WrapV = 2,
        Mask AlphaMask = default);

    private readonly Surface[] surfaces;
    private readonly Vector3 center;
    private readonly float radius;
    private readonly Vector3[] projected;
    private int[] pixels = [];
    private float[] depth = [];
    private int width, height;
    private long samplesLeft;
    public bool WasLimited => samplesLeft < 0;
    internal Vector3 Center => center;
    internal float Radius => radius;

    private readonly bool[] hidden;

    public OrasRasterizer(params Surface[] surfaces) : this(surfaces, new bool[surfaces.Length]) { }

    // Use the initial visibility to fit the camera. Later changes toggle draws
    // without moving the camera or allocating a new render target every frame.
    internal OrasRasterizer(Surface[] surfaces, bool[] hidden)
    {
        this.hidden = hidden;
        this.surfaces = surfaces;
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        int capacity = 0;
        for (int i = 0; i < surfaces.Length; i++)
        {
            var mesh = surfaces[i];
            capacity = Math.Max(capacity, mesh.Positions.Length);
            if (hidden[i]) continue;
            foreach (var p in mesh.Positions)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        }
        projected = new Vector3[capacity];
        center = (min + max) * 0.5f;
        // A bounding sphere keeps the scale fixed as the user orbits.
        float r2 = 0;
        for (int i = 0; i < surfaces.Length; i++)
        {
            if (hidden[i]) continue;
            foreach (var p in surfaces[i].Positions)
                r2 = Math.Max(r2, Vector3.DistanceSquared(p, center));
        }
        radius = MathF.Sqrt(r2);
    }

    /// <summary>Returns a transparent ARGB frame, reused until the next render.</summary>
    public int[] Render(int width, int height, float yaw = 0, float pitch = 0,
        float zoom = 1, Vector2 pan = default, float wireWidth = 0)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 16_777_216)
            throw new ArgumentOutOfRangeException(nameof(width), "Invalid preview dimensions.");
        this.width = width;
        this.height = height;
        // A malformed replacement can repeat a full-screen triangle hundreds of
        // thousands of times. Bound the raster work per frame on the UI thread.
        samplesLeft = Math.Max(4_000_000L, 64L * width * height);
        if (pixels.Length != width * height)
        {
            pixels = new int[width * height];
            depth = new float[pixels.Length];
        }
        else
            Array.Clear(pixels);
        if (radius <= 0 || !float.IsFinite(radius))
            return pixels;
        Array.Fill(depth, float.NegativeInfinity);

        var rotation = Matrix4x4.CreateRotationY(yaw) * Matrix4x4.CreateRotationX(pitch);
        float scale = Math.Min(width, height) * 0.46f * zoom / radius;
        Vector3 offset = new(width * 0.5f + pan.X, height * 0.5f + pan.Y, 0);
        for (int draw = 0; draw < surfaces.Length; draw++)
        {
            if (hidden[draw]) continue;
            var mesh = surfaces[draw];
            for (int i = 0; i < mesh.Positions.Length; i++)
            {
                var p = Vector3.Transform(mesh.Positions[i] - center, rotation);
                projected[i] = offset + new Vector3(p.X, -p.Y, p.Z) * scale;
            }

            bool textured = mesh.Width > 0 && mesh.Height > 0 &&
                mesh.Pixels?.LongLength == (long)mesh.Width * mesh.Height &&
                mesh.UV?.Length == mesh.Positions.Length;
            var mask = mesh.AlphaMask;
            bool masked = textured && mask.Width > 0 && mask.Height > 0 &&
                mask.Pixels?.LongLength == (long)mask.Width * mask.Height &&
                mask.UV?.Length == mesh.Positions.Length;
            var indices = mesh.Indices;
            for (int i = 2; i < indices.Length; i += 3)
            {
                int a = indices[i - 2], b = indices[i - 1], c = indices[i];
                var n = (uint)mesh.Positions.Length;
                if ((uint)a < n && (uint)b < n && (uint)c < n)
                    DrawTriangle(mesh, a, b, c, textured, masked, wireWidth);
                if (WasLimited)
                    return pixels;
            }
        }
        return pixels;
    }

    // Rasterize on pixel centers. The orthographic projection makes screen-space
    // barycentric weights valid for interpolating both Z and UVs.
    private void DrawTriangle(in Surface mesh, int i, int j, int k, bool textured, bool masked, float wire)
    {
        Vector3 a = projected[i], b = projected[j], c = projected[k];
        Vector3 ab = b - a, ac = c - a;
        Vector3 normal = Vector3.Cross(ab, ac);
        float area = normal.Z;
        if (!float.IsFinite(area) || Math.Abs(area) < 0.0001f)
            return;
        var min = Vector3.Min(Vector3.Min(a, b), c);
        var max = Vector3.Max(Vector3.Max(a, b), c);
        int x0 = Math.Max(0, (int)min.X), x1 = Math.Min(width - 1, (int)max.X);
        int y0 = Math.Max(0, (int)min.Y), y1 = Math.Min(height - 1, (int)max.Y);
        if (x0 > x1 || y0 > y1)
            return;
        samplesLeft -= (long)(x1 - x0 + 1) * (y1 - y0 + 1);
        if (WasLimited)
            return;

        float inv = 1 / area;
        Vector2 du = new(ac.Y * inv, -ac.X * inv);
        Vector2 dv = new(-ab.Y * inv, ab.X * inv);
        // Two-sided shading keeps meshes with reversed winding visible.
        normal = Vector3.Normalize(normal) * Math.Sign(area);
        float light = Math.Max(0, Vector3.Dot(normal, new Vector3(-0.4f, -0.5f, 0.76f)));
        float shade = textured ? 0.82f + 0.18f * light : 0.57f + 0.43f * light;
        float edgeU = wire * du.Length(), edgeV = wire * dv.Length(), edgeW = wire * (du + dv).Length();
        Vector2 uvA = textured ? mesh.UV[i] : default;
        Vector2 uvAB = textured ? mesh.UV[j] - uvA : default;
        Vector2 uvAC = textured ? mesh.UV[k] - uvA : default;
        var mask = mesh.AlphaMask;
        Vector2 maskA = masked ? mask.UV[i] : default;
        Vector2 maskAB = masked ? mask.UV[j] - maskA : default;
        Vector2 maskAC = masked ? mask.UV[k] - maskA : default;

        for (int y = y0; y <= y1; y++)
        {
            float dy = y + 0.5f - a.Y;
            for (int x = x0; x <= x1; x++)
            {
                float dx = x + 0.5f - a.X;
                float u = du.X * dx + du.Y * dy;
                float v = dv.X * dx + dv.Y * dy;
                float w = 1 - u - v;
                if (u < -1e-6f || v < -1e-6f || w < -1e-6f)
                    continue;
                float z = a.Z + u * ab.Z + v * ac.Z;
                int p = y * width + x;
                if (z < depth[p])
                    continue;
                int color = unchecked((int)0xFFD3DFEA);
                if (textured)
                {
                    Vector2 uv = uvA + uvAB * u + uvAC * v;
                    // BCH UVs start at the bottom left. The decoder returns top-down rows.
                    int tx = Texel(uv.X, mesh.Width, mesh.WrapU);
                    int ty = Texel(1 - uv.Y, mesh.Height, mesh.WrapV);
                    if (tx < 0 || ty < 0)
                        continue;
                    color = mesh.Pixels[ty * mesh.Width + tx];
                    int alpha = color >>> 24;
                    if (masked)
                    {
                        Vector2 coords = maskA + maskAB * u + maskAC * v;
                        int mx = Texel(coords.X, mask.Width, mask.WrapU);
                        int my = Texel(1 - coords.Y, mask.Height, mask.WrapV);
                        if (mx < 0 || my < 0)
                            continue;
                        int coverage = mask.Pixels[my * mask.Width + mx] >>> 24;
                        alpha = (alpha * coverage + 127) / 255;
                    }
                    if (alpha < 128)
                        continue;
                }
                depth[p] = z;
                pixels[p] = wire > 0 && (u <= edgeU || v <= edgeV || w <= edgeW)
                    ? unchecked((int)0xFF182F49)
                    : Shade(color, shade);
            }
        }
    }

    // Apply the BCH sampler after interpolation; a triangle may cross a mirrored seam.
    // 0 clamps to the edge, 1 uses a transparent border, 2 repeats, 3 mirrors.
    private static int Texel(float coordinate, int length, int mode)
    {
        if (mode is 0 or 1)
        {
            if (mode == 1 && (coordinate is < 0 or > 1))
                return -1;
            coordinate = Math.Clamp(coordinate, 0, 1);
        }
        else
        {
            float tile = MathF.Floor(coordinate);
            coordinate -= tile;
            if (mode == 3 && ((int)tile & 1) != 0)
                coordinate = 1 - coordinate;
        }
        return Math.Clamp((int)(coordinate * length), 0, length - 1);
    }

    private static int Shade(int color, float value) => unchecked((int)0xFF000000) |
        ((int)(((color >> 16) & 255) * value) << 16) |
        ((int)(((color >> 8) & 255) * value) << 8) |
        (int)((color & 255) * value);
}
