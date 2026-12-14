using System;
using System.Numerics;
using pk3DS.Core.Oras;
using Surface = pk3DS.Core.Oras.OrasRasterizer.Surface;

public static class RasterChecks
{
    public static void Run()
    {
        const int red = unchecked((int)0xFFFF0000), blue = unchecked((int)0xFF0000FF);
        static Surface Triangle(float z, int color) => new(
            [new(-1, -1, z), new(1, -1, z), new(0, 1, z)],
            [Vector2.Zero, Vector2.Zero, Vector2.Zero], [0, 1, 2], [color], 1, 1);
        const int center = 32 * 64 + 32;
        var front = Triangle(1, red);
        var back = Triangle(-1, blue);
        var scene = new OrasRasterizer(front, back);
        var pixels = scene.Render(64, 64);
        if ((pixels[center] & 0xFF0000) == 0 || pixels[0] != 0)
            throw new Exception("Depth test or background failed.");
        if ((scene.Render(64, 64, yaw: MathF.PI)[center] & 255) == 0)
            throw new Exception("Orbit did not reveal the back surface.");
        if (scene.Render(64, 64, pan: new Vector2(48, 0))[center] != 0)
            throw new Exception("Pan failed to clear previous pixels.");

        var transparent = new OrasRasterizer(back, Triangle(1, 0));
        if ((transparent.Render(64, 64)[center] & 255) == 0)
            throw new Exception("A transparent fragment occluded a solid surface.");

        // Negative U wraps to the right half. Positive V samples the upper row.
        Vector2 uv = new(-0.25f, 0.75f);
        var tiled = front with { UV = [uv, uv, uv], Width = 2, Height = 2, Pixels = [0, blue, 0, 0] };
        if ((new OrasRasterizer(tiled).Render(64, 64)[center] & 255) == 0)
            throw new Exception("BCH texture origin or wrapping failed.");

        int Sample(Vector2 coord, int wrapU, int wrapV)
        {
            var quad = tiled with { UV = [coord, coord, coord], WrapU = wrapU, WrapV = wrapV,
                Pixels = [red, blue, 0, 0] };
            return new OrasRasterizer(quad).Render(64, 64)[center];
        }
        if ((Sample(new(-0.25f, 0.75f), 3, 2) & 0xFF0000) == 0 ||
            (Sample(new(1.25f, 1.25f), 3, 3) & 255) == 0 ||
            (Sample(new(2.25f, 1.75f), 3, 2) & 0xFF0000) == 0)
            throw new Exception("BCH mirrored U/V wrapping failed.");
        if ((Sample(new(1.1f, 0.75f), 0, 2) & 255) == 0 || Sample(new(1.1f, 0.75f), 1, 2) != 0)
            throw new Exception("BCH edge or border handling failed.");
        var seam = tiled with
        {
            UV = [new(0.25f, 0.75f), new(1.75f, 0.75f), new(1, 0.75f)], WrapU = 3
        };
        if ((new OrasRasterizer(seam).Render(64, 64)[center] & 255) == 0)
            throw new Exception("Mirror wrap must happen after interpolation.");

        // The mask uses separate coordinates. A discarded pixel must leave the
        // background surface visible even when the foreground was drawn first.
        int SampleMask(float u, int coverage, int alpha = 255)
        {
            Vector2 q = new(u, 0.5f);
            var mask = new OrasRasterizer.Mask([q, q, q], [0, coverage << 24], 2, 1, 3);
            var layer = front with { AlphaMask = mask, Pixels = [(alpha << 24) | 0xFF0000] };
            return new OrasRasterizer(layer, back).Render(64, 64)[center];
        }
        if ((SampleMask(1.25f, 255) & 0xFF0000) == 0 || (SampleMask(0.25f, 255) & 255) == 0 ||
            (SampleMask(1.25f, 150, 180) & 255) == 0)
            throw new Exception("Alpha masking, mask addressing or alpha modulation failed.");

        var invalid = front with { Indices = [-1, 1, 2, 0, 1, 99, 0, 0, 0] };
        if (Array.Exists(new OrasRasterizer(invalid).Render(64, 64), x => x != 0))
            throw new Exception("Invalid triangles must not draw.");

        var repeated = new int[3 * 3000];
        for (int i = 0; i < repeated.Length; i++)
            repeated[i] = i % 3;
        var overlap = new OrasRasterizer(front with { Indices = repeated });
        overlap.Render(64, 64);
        if (!overlap.WasLimited)
            throw new Exception("Excessive overlap should trigger the preview work limit.");
        overlap.Render(64, 64, zoom: 0.1f);
        if (overlap.WasLimited)
            throw new Exception("The preview work limit should reset between frames.");
    }
}
