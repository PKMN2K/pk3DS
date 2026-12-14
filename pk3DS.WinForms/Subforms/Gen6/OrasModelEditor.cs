using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using pk3DS.Core;
using pk3DS.Core.Oras;

namespace pk3DS.WinForms;

/// <summary>ORAS model GARC browser and non-destructive editor.</summary>
internal sealed partial class OrasModelEditor : Form
{
    private readonly OrasSession session;
    private static readonly string[] Slots =
    [
        "Model", "Normal textures", "Shiny textures", "Extra maps",
        "Battle animations", "Amie animations", "Movement animations", "Lip animations",
    ];
    private readonly ComboBox species = Selector("Pokémon", 205);
    private readonly ComboBox variant = Selector("Visual variant", 125);
    private readonly ComboBox palette = Selector("Texture set", 120);
    private readonly ComboBox texture = Selector("Texture");
    private readonly ComboBox member = Selector("Archive member");
    private readonly ComboBox section = Selector("BCH section");
    private readonly ComboBox animation = Selector("Animation package");
    private readonly Label summary = Note("");
    private readonly Label texInfo = Note("");
    private readonly Label partInfo = Note("");
    private readonly Label status = Note("");
    private readonly PictureBox image = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(224, 229, 237) };
    private readonly OrasViewport view = new() { Dock = DockStyle.Fill };
    private readonly ListBox changes = new() { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
    private readonly Dictionary<int, string> captions = [];
    private readonly Button savePng = MakeButton("Export PNG…"), importPng = MakeButton("Replace PNG…");
    private readonly Button saveBch = MakeButton("Export BCH…"), importBch = MakeButton("Replace BCH…");
    private readonly Button saveObj = MakeButton("Export OBJ…"), export = MakeButton("Export mod…");
    private readonly Button revert = MakeButton("Revert selected file");
    private readonly CheckBox shadow = new() { Text = "Show shadow model", AutoSize = true };
    private readonly CheckBox vines = new() { Text = "Show extended vines", AutoSize = true };
    private readonly TabPage editsTab = new("Edits");
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill, Multiline = true };
    private readonly TableLayoutPanel layout = new() { ColumnCount = 2, RowCount = 5, Dock = DockStyle.Fill };
    private readonly List<(int Section, OrasTexture Value)> textures = [];
    private OrasPlayback playback;
    private byte[][] sections = [];
    private int first = -1;
    private int Number => species.SelectedIndex + 1;
    private int TextureSlot => palette.SelectedIndex + 1;
    private int Current => first + member.SelectedIndex;
    private string Prefix => $"pm{Number:D4}_{variant.SelectedIndex:D2}";
    private bool exporting;
    private static string ohanaPath;

    public static void Open(Form owner, int initial = 1, int form = 0, Action<int> editStats = null, bool sample = false)
    {
        try
        {
            bool project = !sample && Main.Config?.Version == GameVersion.ORAS && Main.RomFSPath != null;
            string path = project ? Path.Combine(Main.RomFSPath, "a", "0", "0", "8") : null;
            if (sample)
            {
                path = Path.Combine(AppContext.BaseDirectory, "Samples", "Owlet.garc");
                if (!File.Exists(path)) throw new FileNotFoundException("Extract the entire pk3DS folder, including Samples/Owlet.garc.");
                editStats = null;
            }
            if (!File.Exists(path))
            {
                using var dialog = new OpenFileDialog
                {
                    Title = "Select the ORAS model archive from RomFS (a/0/0/8)",
                    Filter = "ORAS model archive|*.*",
                };
                if (dialog.ShowDialog(owner) != DialogResult.OK) return;
                path = dialog.FileName;
                project = false;
            }
            var names = project && Main.Config.GameTextStrings != null ? Main.Config.GetText(TextName.SpeciesNames) : null;
            if (sample) names = ["", "Owlet"];
            using var data = new OrasSession(path);
            using var editor = new OrasModelEditor(data, names, initial, form, names != null ? editStats : null);
            editor.ShowDialog(owner);
        }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message, "ORAS model editor", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    internal OrasModelEditor(OrasSession data, string[] names, int initial, int form, Action<int> editStats)
    {
        session = data;
        SuspendLayout();
        Text = "ORAS Model Editor  ·  pk3DS";
        Font = new Font("Segoe UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(870, 610);
        ClientSize = new Size(1050, 702);
        Padding = new Padding(12, 10, 12, 8);
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 334));
        foreach (var mode in new[] { SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize })
            layout.RowStyles.Add(new RowStyle(mode, mode == SizeType.Percent ? 100 : 0));

        species.BeginUpdate();
        int limit = session.SpeciesLimit;
        if (limit == 0) throw new InvalidDataException("Missing ORAS model lookup table.");
        for (int i = 1; i <= limit; i++)
            species.Items.Add(names?.Length > i ? $"{names[i]}   #{i:D3}" : $"Pokédex  #{i:D3}");
        species.EndUpdate();
        species.AutoCompleteSource = AutoCompleteSource.ListItems;
        species.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
        species.SelectedIndex = Math.Clamp(initial, 1, limit) - 1;
        palette.Items.AddRange(["Normal", "Shiny", "Extra maps"]);
        palette.SelectedIndex = 0;
        member.Items.AddRange(Slots);
        member.SelectedIndex = 0;
        animation.Items.AddRange(["Model and textures only", .. Slots.Skip(4)]);
        animation.SelectedIndex = 0;

        var top = Row(Note("Pokémon"), species, Note("Variant"), variant, Note("Textures"), palette);
        if (editStats != null)
            top.Controls.Add(MakeButton("Personal data…", () => editStats(Number)));
        Place(top, 0, 0, 2);
        Place(view, 0, 1);
        Place(tabs, 1, 1);
        layout.SetRowSpan(tabs, 3);
        Place(BuildTimeline(), 0, 2);
        var wire = new CheckBox { Text = "Wireframe", AutoSize = true, Anchor = AnchorStyles.Left };
        wire.CheckedChanged += (_, _) => view.Wireframe = wire.Checked;
        Place(Row(MakeButton("Reset view", view.ResetView), wire, saveObj, summary), 0, 3);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1 };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        TintButton(export);
        bottom.Controls.Add(status, 0, 0);
        bottom.Controls.Add(export, 1, 0);
        Place(bottom, 0, 4, 2);
        Controls.Add(layout);

        tabs.TabPages.Add(BuildPage(new TabPage("Textures"), image,
            texture, image, texInfo, Row(savePng, importPng)));
        tabs.TabPages.Add(BuildAnimationTab());
        tabs.TabPages.Add(BuildPage(new TabPage("BCH files"), null,
            Note("Resource"), member, Note("Section"), section, partInfo, Row(saveBch, importBch),
            Note("Import a compatible ORAS BCH. Replacement models must match their textures and skeleton. Animation files must use the same bone names.")));
        tabs.TabPages.Add(BuildPage(new TabPage("Ohana"), null,
            Note("Open the current model and texture set in Ohana3DS Rebirth. Include an animation set to try motion playback."),
            animation, MakeButton("Open in Ohana…", LaunchOhana), MakeButton("Save preview .pc…", SavePreview),
            Note("For native skeletal playback, select Animation. This external preview includes BCH resources only. Raw Game Freak motion packs stay in pk3DS.")));
        tabs.TabPages.Add(BuildPage(editsTab, changes, Note("Changed archive members"), changes, revert,
            Note("Export writes a new romfs/a/0/0/8 with all listed edits. Personal data uses the existing pk3DS save path.")));

        tabs.TabPages.Add(BuildPage(new TabPage("Meshes"), null,
            Note("Show extra meshes"), shadow, vines,
            Note("The shadow can cover the body. Vines follow animation visibility when available. Check the box to keep them visible. These options also affect the bind-pose OBJ export.")));
        shadow.CheckedChanged += (_, _) => SetVisibility();
        vines.CheckedChanged += (_, _) => SetVisibility();
        importBch.Click += (_, _) => Attempt(ImportBch);
        saveBch.Click += (_, _) => Attempt(() => Save("bch", $"{Prefix}_{Current}_{section.SelectedIndex}",
            file => File.WriteAllBytes(file, sections[section.SelectedIndex])));
        savePng.Click += (_, _) => Attempt(() => Save("png", $"{Prefix}_{palette.Text}_{texture.SelectedIndex}",
            file => image.Image.Save(file, ImageFormat.Png)));
        importPng.Click += (_, _) => Attempt(ImportPng);
        saveObj.Click += (_, _) => Attempt(() => Save("obj", Prefix, file => OrasMesh.ExportObj(file, playback.ExportMeshes())));
        changes.SelectedIndexChanged += (_, _) => revert.Enabled = changes.SelectedIndex >= 0;
        revert.Click += (_, _) => Attempt(Revert);
        export.Click += async (_, _) => await ExportAsync();
        member.SelectedIndexChanged += (_, _) => ReadSections();
        texture.SelectedIndexChanged += (_, _) => ShowTexture();
        species.SelectedIndexChanged += (_, _) => ChangeSpecies(0);
        palette.SelectedIndexChanged += (_, _) => RefreshScene(true);
        variant.SelectedIndexChanged += (_, _) => { if (variant.SelectedIndex >= 0) RefreshScene(false); };
        FormClosing += (_, e) =>
        {
            e.Cancel = exporting || (session.Unsaved && MessageBox.Show(this, "Close and discard unexported model edits?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes);
        };
        ResumeLayout(true);
        ChangeSpecies(form);
    }

    private static void TintButton(Button button)
    {
        if (SystemInformation.HighContrast) return;
        button.FlatStyle = FlatStyle.Flat;
        button.BackColor = Color.FromArgb(26, 83, 145);
        button.ForeColor = Color.White;
        button.FlatAppearance.BorderSize = 0;
        button.Padding = new Padding(10, 3, 10, 3);
    }

    private void Place(Control c, int column, int row, int span = 1)
    {
        layout.Controls.Add(c, column, row);
        layout.SetColumnSpan(c, span);
    }

    private static Label Note(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(4, 6, 4, 6),
        UseMnemonic = false,
    };

    private static ComboBox Selector(string label, int width = 0) => new()
    {
        AccessibleName = label, DropDownStyle = ComboBoxStyle.DropDownList,
        Dock = width == 0 ? DockStyle.Top : DockStyle.None,
        Width = width == 0 ? 275 : width, DropDownWidth = Math.Max(200, width),
        Anchor = width == 0 ? AnchorStyles.Left | AnchorStyles.Right : AnchorStyles.Left,
    };

    private Button MakeButton(string text, Action action)
    {
        var button = MakeButton(text);
        button.Click += (_, _) => Attempt(action);
        return button;
    }

    private static Button MakeButton(string text) => new()
    {
        Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Padding = new Padding(6, 2, 6, 2), UseVisualStyleBackColor = true, Anchor = AnchorStyles.Left,
    };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    private static TabPage BuildPage(TabPage page, Control stretch, params Control[] controls)
    {
        page.UseVisualStyleBackColor = true;
        page.AutoScroll = true;
        var grid = new TableLayoutPanel { ColumnCount = 1, RowCount = controls.Length, Dock = DockStyle.Fill, Padding = new Padding(7) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < controls.Length; i++)
        {
            var control = controls[i];
            if (control is Label label) label.MaximumSize = new Size(280, 0);
            grid.RowStyles.Add(new RowStyle(control == stretch ? SizeType.Percent : SizeType.AutoSize, control == stretch ? 100 : 0));
            grid.Controls.Add(control, 0, i);
        }
        page.Controls.Add(grid);
        return page;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            clock?.Dispose();
            image.Image?.Dispose();
        }
        base.Dispose(disposing);
    }
}
