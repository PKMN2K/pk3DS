using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using pk3DS.Core.Oras;

namespace pk3DS.WinForms;

internal sealed class OrasViewport : Control
{
    private OrasRasterizer renderer;
    private OrasMesh[] geometry;
    private Bitmap frame;
    private float yaw, pitch, zoom;
    private Vector2 pan;
    private Point last;
    private MouseButtons drag;
    private bool dirty, wireframe;
    private string emptyMessage = "Select a Pokémon to preview its model.";

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Wireframe
    {
        get => wireframe;
        set { wireframe = value; RefreshFrame(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string EmptyMessage
    {
        get => emptyMessage;
        set { emptyMessage = value; Invalidate(); }
    }

    public OrasViewport()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        TabStop = true;
        AccessibleName = "3D model preview";
        AccessibleDescription = "Use arrow keys to rotate, plus and minus to zoom, and Home to reset.";
        BackColor = SystemColors.Window;
        ForeColor = SystemColors.WindowText;
        ResetView();
    }

    public void SetScene(OrasMesh[] meshes, OrasTexture[] textures)
    {
        bool reset = !ReferenceEquals(geometry, meshes);
        geometry = meshes;
        renderer = null;
        if (meshes is { Length: > 0 })
        {
            var byName = new Dictionary<string, OrasTexture>(StringComparer.OrdinalIgnoreCase);
            foreach (var tex in textures ?? [])
                if (!string.IsNullOrWhiteSpace(tex.Name))
                    byName.TryAdd(tex.Name, tex);

            var surfaces = new OrasRasterizer.Surface[meshes.Length];
            for (int i = 0; i < meshes.Length; i++)
            {
                var mesh = meshes[i];
                byName.TryGetValue(mesh.Texture ?? string.Empty, out var tex);
                if (tex == null && textures?.Length == 1)
                    tex = textures[0];
                surfaces[i] = new(mesh.Positions, mesh.UV, mesh.Indices,
                    tex?.Pixels, tex?.Width ?? 0, tex?.Height ?? 0);
            }
            renderer = new OrasRasterizer(surfaces);
        }
        if (reset)
            ResetView();
        else
            RefreshFrame();
    }

    public void ResetView()
    {
        yaw = -0.28f;
        pitch = 0.12f;
        zoom = 1;
        pan = default;
        RefreshFrame();
    }

    private void RefreshFrame()
    {
        dirty = true;
        Invalidate();
    }

    private void Orbit(float dx, float dy)
    {
        yaw = MathF.IEEERemainder(yaw + dx, 2 * MathF.PI);
        pitch = Math.Clamp(pitch + dy, -1.57f, 1.57f);
        RefreshFrame();
    }

    private void Zoom(float factor, Vector2 anchor)
    {
        float next = Math.Clamp(zoom * factor, 0.1f, 16);
        pan = anchor + (pan - anchor) * (next / zoom);
        zoom = next;
        RefreshFrame();
    }

    private int ContentHeight => Math.Max(1, ClientSize.Height - Font.Height - 12);

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (renderer == null)
            return;
        last = e.Location;
        drag = e.Button;
        Capture = true;
        Cursor = drag == MouseButtons.Left ? Cursors.Hand : Cursors.SizeAll;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && drag != MouseButtons.None)
        {
            drag = MouseButtons.None;
            Cursor = Cursors.Default;
            RefreshFrame();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (drag == MouseButtons.None)
            return;
        int dx = e.X - last.X, dy = e.Y - last.Y;
        last = e.Location;
        if (drag == MouseButtons.Left)
            Orbit(dx * 0.012f, dy * 0.012f);
        else if (drag is MouseButtons.Right or MouseButtons.Middle)
        {
            pan += new Vector2(dx, dy);
            RefreshFrame();
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        ResetView();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        float step = (ModifierKeys & Keys.Shift) != 0 ? 1.035f : 1.16f;
        Zoom(MathF.Pow(step, e.Delta / 120f), new Vector2(e.X - Width / 2f, e.Y - ContentHeight / 2f));
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Home || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Left: Orbit(-0.15f, 0); break;
            case Keys.Right: Orbit(0.15f, 0); break;
            case Keys.Up: Orbit(0, -0.15f); break;
            case Keys.Down: Orbit(0, 0.15f); break;
            case Keys.Add or Keys.Oemplus: Zoom(1.16f, default); break;
            case Keys.Subtract or Keys.OemMinus: Zoom(1 / 1.16f, default); break;
            case Keys.Home: ResetView(); break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnResize(EventArgs e)
    {
        dirty = true;
        base.OnResize(e);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        dirty = true;
        base.OnFontChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Width <= 0 || Height <= 0)
            return;
        var g = e.Graphics;
        const TextFormatFlags centered = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix;
        if (renderer == null)
        {
            TextRenderer.DrawText(g, emptyMessage, Font, Rectangle.Inflate(ClientRectangle, -10, -4),
                ForeColor, centered | TextFormatFlags.WordBreak);
            return;
        }

        var view = new Rectangle(0, 0, ClientSize.Width, ContentHeight);
        if (!SystemInformation.HighContrast)
        {
            using var fill = new LinearGradientBrush(view, Color.FromArgb(248, 250, 254),
                Color.FromArgb(218, 227, 238), LinearGradientMode.Vertical);
            g.FillRectangle(fill, view);
        }
        if (dirty)
            Render(view);
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(frame, view, 0, 0, frame.Width, frame.Height, GraphicsUnit.Pixel);

        var caption = new Rectangle(0, view.Bottom, Width, Height - view.Bottom);
        string help = "Drag to orbit   ·   Right-drag to pan   ·   Wheel to zoom   ·   Double-click to reset";
        if (TextRenderer.MeasureText(help, Font).Width > Width)
            help = "Drag to orbit   ·   Wheel to zoom   ·   Home to reset";
        if (TextRenderer.MeasureText(help, Font).Width > Width)
            help = "Drag to orbit   ·   Wheel to zoom";
        if (renderer.WasLimited)
            help = "Partial preview   ·   Too many overlapping triangles";
        TextRenderer.DrawText(g, help, Font, caption, ForeColor, centered | TextFormatFlags.SingleLine);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, view);
    }

    private void Render(Rectangle view)
    {
        // Use a smaller buffer during a drag. Releasing the mouse restores the
        // supersampled view, still capped on high-DPI monitors.
        float budget = drag == MouseButtons.None ? 1_048_576f : 262_144f;
        float scale = Math.Min(2f, MathF.Sqrt(budget / view.Width / view.Height));
        int w = Math.Max(1, (int)(view.Width * scale));
        int h = Math.Max(1, (int)(view.Height * scale));
        var data = renderer.Render(w, h, yaw, pitch, zoom, pan * scale, wireframe ? 0.65f * scale : 0);
        const PixelFormat format = PixelFormat.Format32bppPArgb;
        if (frame == null || frame.Width != w || frame.Height != h)
        {
            frame?.Dispose();
            frame = new Bitmap(w, h, format);
        }
        var bits = frame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, format);
        try { Marshal.Copy(data, 0, bits.Scan0, data.Length); }
        finally { frame.UnlockBits(bits); }
        dirty = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            frame?.Dispose();
        base.Dispose(disposing);
    }
}
