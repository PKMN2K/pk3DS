using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using pk3DS.Core.Oras;

namespace pk3DS.WinForms;

internal sealed partial class OrasModelEditor
{
    private void ChangeSpecies(int personalForm)
    {
        first = -1;
        variant.Items.Clear();
        try
        {
            var (_, count, flags) = session.Species(Number);
            bool genderPair = count > 1 && (flags & 2) != 0;
            for (int i = 0; i < count; i++)
                variant.Items.Add(i switch
                {
                    0 => genderPair ? "Base  ♂" : "Base",
                    1 when genderPair => "Base  ♀",
                    _ => $"Variant {i + 1}",
                });
            // The archive, not the Personal data table, determines available variants.
            int suggested = personalForm + (genderPair && personalForm > 0 ? 1 : 0);
            variant.SelectedIndex = suggested < count ? suggested : 0;
        }
        catch (Exception ex)
        {
            ClearScene(ex.Message);
        }
    }

    private void ClearScene(string message)
    {
        first = -1;
        ResetPlayback();
        view.SetScene(null);
        view.EmptyMessage = message;
        summary.Text = "";
        saveObj.Enabled = false;
        textures.Clear();
        texture.Items.Clear();
        ShowTexture();
        ReadSections();
        ShowChanges();
    }

    private void RefreshScene(bool preserveCamera)
    {
        if (variant.SelectedIndex < 0) return;
        int chosen = preserveCamera ? Math.Max(texture.SelectedIndex, 0) : 0;
        var errors = new List<string>();
        try
        {
            first = OrasArchive.FirstMember(session.Species(Number).FirstModel + variant.SelectedIndex);
            OrasMesh[] meshes = [];
            if (!preserveCamera)
            {
                ResetPlayback();
                shadow.Enabled = vines.Enabled = false;
                try
                {
                    meshes = session.Sections(first).SelectMany(OrasMesh.Decode).ToArray();
                    shadow.Enabled = meshes.Any(m => m.IsShadow);
                    vines.Enabled = meshes.Any(m => m.IsVine);
                }
                catch (Exception ex) { errors.Add(ex.Message); }
            }
            textures.Clear();
            texture.Items.Clear();
            try
            {
                var files = session.Sections(first + TextureSlot);
                for (int i = 0; i < files.Length; i++)
                    foreach (var t in OrasTexture.Decode(files[i]))
                    {
                        textures.Add((i, t));
                        texture.Items.Add(t.Name.Length > 0 ? t.Name : $"Texture {textures.Count}");
                    }
            }
            catch (Exception ex) { errors.Add(ex.Message); }
            if (textures.Count > 0) texture.SelectedIndex = Math.Min(chosen, textures.Count - 1);
            else ShowTexture();
            var paletteTextures = textures.Select(t => t.Value).ToArray();
            if (!preserveCamera && meshes.Length != 0)
            {
                playback = new OrasPlayback(meshes, paletteTextures);
                SetVisibility();
                motionSet.SelectedIndex = 0;
            }
            else if (preserveCamera)
                playback?.SetTextures(paletteTextures);
            saveObj.Enabled = playback != null;
            view.EmptyMessage = errors.FirstOrDefault() ?? "No supported geometry. Try the Ohana tab.";
            view.SetScene(playback);
            UpdateSummary();
            ReadSections();
            ShowChanges();
            if (errors.Count != 0) status.Text = string.Join("  ", errors);
        }
        catch (Exception ex) { ClearScene(ex.Message); }
    }

    private void ReadSections()
    {
        int selected = Math.Max(section.SelectedIndex, 0);
        sections = [];
        section.Items.Clear();
        importBch.Enabled = saveBch.Enabled = false;
        partInfo.Text = "";
        if (first < 0 || member.SelectedIndex < 0) return;
        try
        {
            sections = session.Sections(Current);
            for (int i = 0; i < sections.Length; i++)
                section.Items.Add($"BCH {i + 1:D2}    ·    {sections[i].Length:N0} bytes");
            if (sections.Length != 0)
                section.SelectedIndex = Math.Min(selected, sections.Length - 1);
            importBch.Enabled = saveBch.Enabled = sections.Length != 0;
            partInfo.Text = $"Member {Current:D4}    ·    {sections.Length} BCH section(s)";
        }
        catch (Exception ex) { partInfo.Text = $"Member {Current:D4}    ·    {ex.Message}"; }
    }

    private void ShowTexture()
    {
        var old = image.Image;
        image.Image = null;
        old?.Dispose();
        int index = texture.SelectedIndex;
        savePng.Enabled = importPng.Enabled = false;
        texInfo.Text = "No texture selected.";
        if (index < 0 || index >= textures.Count) return;
        var t = textures[index].Value;
        var bitmap = new Bitmap(t.Width, t.Height, PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, t.Width, t.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(t.Pixels, 0, data.Scan0, t.Pixels.Length); }
        finally { bitmap.UnlockBits(data); }
        image.Image = bitmap;
        texInfo.Text = $"{t.Width} × {t.Height}   ·   {t.Format}   ·   {t.Levels} mip level(s)" +
            (t.CanReplace ? "" : "   ·   Preview only");
        savePng.Enabled = true;
        importPng.Enabled = t.CanReplace;
    }

    private void ImportPng()
    {
        var t = textures[texture.SelectedIndex].Value;
        using var picker = new OpenFileDialog { Title = $"Replace {t.Name} ({t.Width} × {t.Height})", Filter = "PNG image|*.png" };
        if (picker.ShowDialog(this) == DialogResult.OK)
            ReplaceTexture(picker.FileName);
    }

    internal void ReplaceTexture(string path)
    {
        var (part, t) = textures[texture.SelectedIndex];
        using var png = new Bitmap(path);
        if (png.RawFormat.Guid != ImageFormat.Png.Guid || png.Width != t.Width || png.Height != t.Height)
            throw new InvalidDataException($"Choose a {t.Width} × {t.Height} PNG.");
        var pixels = new int[t.Pixels.Length];
        var data = png.LockBits(new Rectangle(0, 0, t.Width, t.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < t.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * t.Width, t.Width);
        }
        finally { png.UnlockBits(data); }
        int id = first + TextureSlot;
        Stage(id, part, t.Replace(session.Sections(id)[part], pixels));
    }

    private void ImportBch()
    {
        using var picker = new OpenFileDialog { Title = $"Replace {member.Text} · {section.Text}", Filter = "ORAS BCH|*.bch" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        if (new FileInfo(picker.FileName).Length > 64 * 1024 * 1024)
            throw new InvalidDataException("This BCH exceeds 64 MiB.");
        Stage(Current, section.SelectedIndex, File.ReadAllBytes(picker.FileName));
    }

    private void Stage(int id, int part, byte[] replacement)
    {
        session.Replace(id, part, replacement);
        captions[id] = $"#{Number:D3} · {variant.Text} · {Slots[id - first]}";
        RefreshScene(id != first);
        RefreshMotionMember(id);
    }

    private void ShowChanges()
    {
        changes.Items.Clear();
        foreach (int id in session.Changes) changes.Items.Add($"{id:D4}   {captions[id]}");
        revert.Enabled = false;
        editsTab.Text = session.ChangeCount == 0 ? "Edits" : $"Edits ({session.ChangeCount})";
        export.Enabled = session.ChangeCount != 0;
        status.Text = session.ChangeCount == 0
            ? "Model edits stay in memory until you export. The source archive stays unchanged."
            : $"{session.ChangeCount} edited file(s)   ·   " + (session.Unsaved ? "Pending export" : "Exported");
    }

    private void Revert()
    {
        if (changes.SelectedIndex < 0) return;
        int id = session.Changes.ElementAt(changes.SelectedIndex);
        session.Revert(id);
        if (id >= first && id < first + 8)
        {
            RefreshScene(id != first);
            RefreshMotionMember(id);
        }
        else ShowChanges();
    }

    private async Task ExportAsync()
    {
        using var picker = new FolderBrowserDialog
        {
            UseDescriptionForTitle = true,
            Description = "Choose an output folder. A new romfs/a/0/0/8 will be created inside.",
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        string path = Path.Combine(picker.SelectedPath, "romfs", "a", "0", "0", "8");
        exporting = true;
        layout.Enabled = false;
        UseWaitCursor = true;
        status.Text = "Writing a new archive and checking the edited files…";
        try
        {
            if (File.Exists(path)) throw new IOException("That folder already contains romfs/a/0/0/8. Select a new folder.");
            await Task.Run(() => session.Export(path));
            ShowChanges();
            MessageBox.Show(this, $"Model archive exported and verified.\n\n{path}", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { ShowChanges(); Alert(ex); }
        finally { exporting = false; layout.Enabled = true; UseWaitCursor = false; }
    }

    private byte[] Preview()
    {
        if (first < 0) throw new InvalidOperationException("Choose a valid model first.");
        int motion = animation.SelectedIndex == 0 ? 0 : animation.SelectedIndex + 3;
        return session.Preview(first, TextureSlot, motion);
    }

    private void SavePreview() => Save("pc", $"{Prefix}_{palette.Text}", file => File.WriteAllBytes(file, Preview()));

    private void LaunchOhana()
    {
        var preview = Preview();
        if (!File.Exists(ohanaPath))
        {
            using var dialog = new OpenFileDialog { Title = "Locate your Ohana3DS Rebirth executable", Filter = "Ohana3DS Rebirth|*.exe" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            ohanaPath = dialog.FileName;
        }
        string file = Path.Combine(Path.GetTempPath(), $"{Prefix}_{Guid.NewGuid():N}.pc");
        File.WriteAllBytes(file, preview);
        try
        {
            var start = new ProcessStartInfo(ohanaPath) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(ohanaPath) };
            start.ArgumentList.Add(file);
            var process = Process.Start(start) ?? throw new IOException("Could not start Ohana3DS Rebirth.");
            _ = CleanupAsync(process, file);
        }
        catch { ohanaPath = null; File.Delete(file); throw; }
    }

    private static async Task CleanupAsync(Process process, string path)
    {
        try
        {
            using (process) await process.WaitForExitAsync().ConfigureAwait(false);
            File.Delete(path);
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    private void Save(string extension, string name, Action<string> write)
    {
        using var picker = new SaveFileDialog
        {
            Filter = $"{extension.ToUpperInvariant()} files|*.{extension}",
            FileName = $"{name}.{extension}", DefaultExt = extension, AddExtension = true,
        };
        if (picker.ShowDialog(this) == DialogResult.OK) write(picker.FileName);
    }

    private void Attempt(Action action)
    {
        try { action(); }
        catch (Exception ex) { Alert(ex); }
    }

    private void Alert(Exception ex) => MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
