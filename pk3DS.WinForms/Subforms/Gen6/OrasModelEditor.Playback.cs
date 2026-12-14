using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using pk3DS.Core.Oras;

namespace pk3DS.WinForms;

internal sealed partial class OrasModelEditor
{
    private readonly Timer clock = new() { Interval = 16 };
    private readonly Stopwatch elapsed = new();
    private readonly Button play = MakeButton("Play"), stop = MakeButton("Stop");
    private readonly Button back = MakeButton("−1 frame"), next = MakeButton("+1 frame");
    private readonly ComboBox motionSet = Selector("Motion source"), clip = Selector("Animation clip");
    private readonly ComboBox speed = Selector("Playback speed", 82);
    private readonly CheckBox loop = new() { Text = "Loop", AutoSize = true, Checked = true, Anchor = AnchorStyles.Left };
    private readonly CheckBox fit = new() { Text = "Fit motion", AutoSize = true, Checked = true, Anchor = AnchorStyles.Left };
    private readonly Label frameTime = Note("No clip"), motionInfo = Note("");
    private readonly TrackBar timeline = new()
    {
        AccessibleName = "Animation frame", TickStyle = TickStyle.None, Dock = DockStyle.Fill,
        AutoSize = false, Height = 28, Anchor = AnchorStyles.Left | AnchorStyles.Right, LargeChange = 5,
    };

    private OrasMotion[] clips = [], externalClips = [];
    private bool updatingTime;

    private Control BuildTimeline()
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4, RowCount = 1 };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        TintButton(play);
        play.AccessibleName = "Play or pause";
        row.Controls.Add(play, 0, 0);
        row.Controls.Add(stop, 1, 0);
        row.Controls.Add(timeline, 2, 0);
        row.Controls.Add(frameTime, 3, 0);
        timeline.ValueChanged += (_, _) =>
        {
            if (!updatingTime) Seek(timeline.Value);
        };
        play.Click += (_, _) => TogglePlayback();
        stop.Click += (_, _) => StopPlayback();
        back.Click += (_, _) => Seek(MathF.Ceiling(playback.Frame) - 1);
        next.Click += (_, _) => Seek(MathF.Floor(playback.Frame) + 1);
        view.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Space) return;
            TogglePlayback();
            e.SuppressKeyPress = true;
        };
        clock.Tick += (_, _) =>
        {
            if (playback?.Motion == null || !Visible || !layout.Enabled || WindowState == FormWindowState.Minimized)
            {
                elapsed.Restart();
                return;
            }
            double delta = elapsed.Elapsed.TotalSeconds;
            elapsed.Restart();
            float rate = speed.SelectedIndex switch { 0 => .25f, 1 => .5f, 3 => 1.5f, 4 => 2f, _ => 1f };
            try
            {
                if (!playback.Advance(delta, rate, loop.Checked)) PausePlayback();
                DisplayFrame();
            }
            catch (Exception ex) { MotionError(ex); }
        };
        return row;
    }

    private TabPage BuildAnimationTab()
    {
        motionSet.Items.AddRange([Slots[4], Slots[5], Slots[6], Slots[7]]);
        motionSet.SelectedIndexChanged += (_, _) => ReadMotionSet();
        speed.Items.AddRange(["0.25×", "0.5×", "1×", "1.5×", "2×"]);
        speed.SelectedIndex = 2;
        fit.CheckedChanged += (_, _) => DisplayFrame();
        clip.DropDownWidth = 365;
        clip.SelectedIndexChanged += (_, _) => SelectClip();
        return BuildPage(new TabPage("Animation"), null,
            Note("Motion source"), motionSet, Note("Clip"), clip, motionInfo,
            Row(Note("Speed"), speed), Row(loop, fit), Row(back, next),
            MakeButton("Open motion file…", PickMotionFile),
            Note("Preview a compatible motion file without editing the archive. Drag the timeline to seek. Stop restores the resting pose."));
    }

    private void UpdateSummary() => summary.Text = playback == null ? "" :
        $"{playback.Triangles:N0} triangles   ·   {textures.Count} texture{(textures.Count == 1 ? "" : "s")}";

    private void SetVisibility()
    {
        if (playback == null) return;
        playback.ShowShadow = shadow.Checked;
        playback.ShowVines = vines.Checked;
        playback.UpdateVisibility();
        DisplayFrame();
    }

    private void ResetPlayback()
    {
        PausePlayback();
        playback = null;
        motionSet.SelectedIndex = -1;
        if (motionSet.Items.Count > 4) motionSet.Items.RemoveAt(4);
        clips = externalClips = [];
        clip.Items.Clear();
        motionInfo.Text = "Choose a model before loading a clip.";
        DisplayFrame();
    }

    private void RefreshMotionMember(int memberId)
    {
        if (motionSet.SelectedIndex is >= 0 and < 4 && memberId == first + motionSet.SelectedIndex + 4)
            ReadMotionSet();
    }

    private void ReadMotionSet()
    {
        if (playback == null || motionSet.SelectedIndex < 0) return;
        PausePlayback();
        playback.Select(null);
        clips = [];
        clip.Items.Clear();
        try
        {
            clips = motionSet.SelectedIndex == 4 ? externalClips : session.Motions(first, motionSet.SelectedIndex + 4);
            if (clips.Length == 0)
                motionInfo.Text = "No skeletal clips here. Try another source or open a motion file.";
            else
            {
                for (int i = 0; i < clips.Length; i++)
                    clip.Items.Add(string.IsNullOrWhiteSpace(clips[i].Name) ? $"Clip {i + 1}" : clips[i].Name);
                clip.SelectedIndex = 0;
            }
        }
        catch (Exception ex) { motionInfo.Text = ex.Message; }
        DisplayFrame();
    }

    private void PickMotionFile()
    {
        if (playback == null) throw new InvalidOperationException("Choose a model first.");
        PausePlayback();
        DisplayFrame();
        using var picker = new OpenFileDialog
        {
            Title = "Preview an animation on the current model",
            Filter = "Skeletal animations|*.bch;*.bs;*.pc;*.bin;*.pb;*.pk;*.gfbanm;*.gfmot|All files|*.*",
        };
        if (picker.ShowDialog(this) == DialogResult.OK) LoadMotionFile(picker.FileName);
    }

    internal void LoadMotionFile(string path)
    {
        if (new FileInfo(path).Length > 64 * 1024 * 1024)
            throw new InvalidDataException("The animation file exceeds 64 MiB.");
        var found = OrasPlayback.ReadClips(File.ReadAllBytes(path));
        if (found.Length == 0)
            throw new InvalidDataException("This file has no supported skeletal animations.");
        externalClips = found;
        if (motionSet.Items.Count > 4) motionSet.Items.RemoveAt(4);
        motionSet.Items.Add("File  ·  " + Path.GetFileName(path));
        motionSet.SelectedIndex = 4;
    }

    private void SelectClip()
    {
        if (playback == null || clip.SelectedIndex < 0) return;
        bool resume = clock.Enabled;
        PausePlayback();
        try
        {
            var motion = clips[clip.SelectedIndex];
            playback.Select(motion);
            motionInfo.Text = $"{motion.Frames / 30:0.##} s   ·   30 fps   ·   {playback.MatchedBones} of {motion.Bones.Length} tracks matched";
            if (resume) TogglePlayback();
        }
        catch (Exception ex) { MotionError(ex); }
        DisplayFrame();
    }

    private void TogglePlayback()
    {
        if (playback?.Motion == null) return;
        if (clock.Enabled) PausePlayback();
        else
        {
            try
            {
                if (playback.AtRest || playback.Frame >= playback.Motion.Frames)
                    playback.Seek(0);
                elapsed.Restart();
                clock.Start();
            }
            catch (Exception ex) { MotionError(ex); }
        }
        DisplayFrame();
    }

    private void Seek(float frame)
    {
        if (playback?.Motion == null) return;
        PausePlayback();
        try { playback.Seek(frame); }
        catch (Exception ex) { MotionError(ex); }
        DisplayFrame();
    }

    private void PausePlayback()
    {
        clock.Stop();
        elapsed.Reset();
    }

    private void StopPlayback()
    {
        PausePlayback();
        playback?.Stop();
        DisplayFrame();
    }

    private void MotionError(Exception ex)
    {
        PausePlayback();
        playback?.Select(null);
        motionInfo.Text = ex.Message;
        DisplayFrame();
    }

    private void DisplayFrame()
    {
        bool ready = playback?.Motion != null;
        play.Enabled = stop.Enabled = timeline.Enabled = next.Enabled = back.Enabled = ready;
        play.Text = clock.Enabled ? "Pause" : "Play";
        int end = ready ? (int)MathF.Ceiling(playback.Motion.Frames) : 0;
        int position = ready ? (int)MathF.Floor(playback.Frame) : 0;
        updatingTime = true;
        try
        {
            timeline.Maximum = end;
            timeline.Value = Math.Clamp(position, 0, end);
        }
        finally { updatingTime = false; }
        frameTime.Text = ready ? $"{position} / {end}" : "No clip";
        view.PoseChanged(clock.Enabled, fit.Checked);
        UpdateSummary();
    }
}
