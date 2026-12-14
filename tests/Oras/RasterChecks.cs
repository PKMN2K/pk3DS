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
