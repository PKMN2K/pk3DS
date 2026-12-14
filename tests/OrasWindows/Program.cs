using System;
using System.Drawing;
using System.Diagnostics;
using System.Threading;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Collections.Generic;
using pk3DS.Core.CTR;
using pk3DS.Core.Oras;
using pk3DS.WinForms;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var work = Directory.CreateTempSubdirectory("pk3ds-ui-");
        try
        {
            string model = Path.Combine(work.FullName, "8");
            ArchiveChecks.MakeArchive(model, Mini.PackMini([MeshChecks.MakeModel()], "PC"),
                Mini.PackMini([TextureChecks.MakeTexture()], "PT"));
            using var session = new OrasSession(args.Length > 0 ? args[0] : model);
            using var form = new OrasModelEditor(session, ["", "Owlet"], 1, 0, null);
            form.Show();
            Application.DoEvents();
            var controls = All(form).ToArray();
            var tabs = controls.OfType<TabControl>().Single();
            var view = controls.OfType<OrasViewport>().Single();
            var picture = controls.OfType<PictureBox>().Single();
            var lists = controls.OfType<ComboBox>().ToArray();
            ComboBox List(string label) => lists.Single(c => c.AccessibleName == label);
            void Verify()
            {
                Application.DoEvents();
                if (picture.Image == null || picture.Width < 100 || view.Width < 275 || view.Height < 250 ||
                    !controls.OfType<Button>().Single(b => b.Text == "Export OBJ…").Enabled)
                    throw new Exception($"Preview did not load or collapsed. View={view.Size} Texture={picture.Size} {view.EmptyMessage}");
            }
            Verify();
            using (var canvas = new Bitmap(form.Width, form.Height))
            {
                form.DrawToBitmap(canvas, new Rectangle(Point.Empty, canvas.Size));
                canvas.Save("Editor.png", ImageFormat.Png);
            }
            if (args.Length > 0)
            {
                var time = controls.OfType<TrackBar>().Single();
                var play = controls.OfType<Button>().Single(b => b.AccessibleName == "Play or pause");
                var stop = controls.OfType<Button>().Single(b => b.Text == "Stop");
                var clips = List("Animation clip");
                tabs.SelectedTab = tabs.TabPages.Cast<TabPage>().Single(t => t.Text == "Animation");
                Application.DoEvents();
                if (clips.Items.Count != 3 || time.Maximum != 72 || !play.Enabled || time.Width < 100)
                    throw new Exception("Missing battle motions or timeline.");
                play.PerformClick();
                var watch = Stopwatch.StartNew();
                while (time.Value == 0 && watch.ElapsedMilliseconds < 5000)
                {
                    Application.DoEvents();
                    Thread.Sleep(12);
                }
                if (time.Value == 0 || play.Text != "Pause") throw new Exception("Preview timer did not advance.");
                play.PerformClick();
                if (play.Text != "Play") throw new Exception("Failed to pause.");
                time.Value = 12;
                controls.OfType<Button>().Single(b => b.Text == "+1 frame").PerformClick();
                if (time.Value != 13) throw new Exception("Failed to step forward.");
                controls.OfType<Button>().Single(b => b.Text == "−1 frame").PerformClick();
                if (time.Value != 12) throw new Exception("Failed to step back.");
                List("Texture set").SelectedIndex = 1;
                List("Texture set").SelectedIndex = 0;
                if (time.Value != 12) throw new Exception("Palette change moved the playhead.");
                using (var frame = new Bitmap(form.Width, form.Height))
                {
                    form.DrawToBitmap(frame, new Rectangle(Point.Empty, frame.Size));
                    frame.Save("Playback.png", ImageFormat.Png);
                }
                stop.PerformClick();
                if (time.Value != 0 || session.Unsaved) throw new Exception("Stop changed the project.");
                form.LoadMotionFile(Path.Combine(AppContext.BaseDirectory, "Samples", "Owlet.bch"));
                if (clips.Items.Count != 2 || time.Maximum != 72) throw new Exception("No external BCH clips.");
                clips.SelectedIndex = 1;
                if (time.Maximum != 32) throw new Exception("Wrong external clip length.");
                time.Value = 16;
                List("Motion source").SelectedIndex = 1;
                if (play.Enabled || clips.Items.Count != 0) throw new Exception("Stale clip after empty package.");
                List("Motion source").SelectedIndex = 0;
                if (!play.Enabled || time.Maximum != 72 || session.ChangeCount != 0)
                    throw new Exception("Motion preview wrote changes or lost archive clips.");
                tabs.SelectedIndex = 0;
                Console.WriteLine("Passed native timer, pause, seek, steps, palette change, stop, empty source and external BCH playback.");
                form.ReplaceTexture(Path.Combine(AppContext.BaseDirectory, "Samples", "Sunset.png"));
                Verify();
                if (!session.Unsaved || session.Changes.Single() != 4)
                    throw new Exception("Replacement did not target the normal texture.");
                string output = Path.Combine(work.FullName, "edited");
                session.Export(output);
                using var check = new OrasSession(output);
                var payload = check.Sections(4).Single();
                var tex = OrasTexture.Decode(payload).Single();
                if (tex.Width != 64 || tex.Pixels[0] != ((Bitmap)picture.Image).GetPixel(0, 0).ToArgb())
                    throw new Exception("The texture preview and saved pixels differ.");
            }
            List("Texture set").SelectedIndex = 1;
            view.Wireframe = true;
            form.Size = form.MinimumSize;
            Verify();
            tabs.SelectedIndex = 2;
            List("Archive member").SelectedIndex = 2;
            if (List("BCH section").Items.Count != 1) throw new Exception("Missing texture BCH");
            tabs.SelectedIndex = 3;
            tabs.SelectedIndex = 4;
            tabs.SelectedIndex = 0;
            List("Pokémon").SelectedIndex = -1;
            if (picture.Image != null) throw new Exception("Stale texture after missing species");
            List("Pokémon").SelectedIndex = 0;
            Verify();
            form.Close();
            Console.WriteLine("Windows form opened, drew the model, switched palettes, resized and recovered from a missing species.");
        }
        finally { work.Delete(true); }
    }

    private static IEnumerable<Control> All(Control parent)
    {
        foreach (Control c in parent.Controls)
        {
            yield return c;
            foreach (Control nested in All(c)) yield return nested;
        }
    }
}
