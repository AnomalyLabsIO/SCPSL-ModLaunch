using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;

namespace SCPSL.ModLaunch;

internal sealed class LauncherWindow : Form
{
    private static readonly (string Header, int Width, Func<ModEntry, string?> GetText) SupportedVersionColumn =
        ("Supported Game Version", 178, entry => entry.Metadata.SupportedGameVersion);
    private static readonly (string Header, int Width, Func<ModEntry, string?> GetText)[] ModColumns =
    [
        ("Name", 155, entry => string.IsNullOrWhiteSpace(entry.Metadata.MelonName) ? entry.Name : entry.Metadata.MelonName),
        ("Version", 80, entry => entry.Metadata.MelonVersion),
        SupportedVersionColumn,
        ("File", 117, entry => entry.Name)
    ];
    private static readonly int SupportedVersionIndex = Array.IndexOf(ModColumns, SupportedVersionColumn);

    private readonly string root;
    private readonly Font emphasisFont;
    private readonly List<Label> mutedLabels = [];
    private readonly ThemeToggleButton themeToggle = new() { Size = new Size(36, 36), Margin = Padding.Empty, Anchor = AnchorStyles.Top | AnchorStyles.Right };
    private readonly ToolTip toolTip = new();
    private LauncherTheme theme;
    private readonly TableLayoutPanel summary = new()
    {
        AutoSize = true, Dock = DockStyle.Top, ColumnCount = 6, RowCount = 6,
        Padding = new Padding(12, 10, 12, 10), Margin = new Padding(0, 0, 0, 12)
    };
    private readonly Label patchStateValue = new() { Text = "Checking…" };
    private readonly Label gameVersionValue = new() { Text = "—" };
    private readonly Label melonVersionValue = new() { Text = "—" };
    private readonly Label modPatchVersionValue = new() { Text = "—" };
    private readonly Label details = new() { AutoSize = true, Visible = false };
    private readonly Label modCount = new() { AutoSize = true, Text = "Checking mods…" };
    private readonly ListView mods = new()
    {
        Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, MultiSelect = false,
        HeaderStyle = ColumnHeaderStyle.Nonclickable, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Detected MelonLoader mods"
    };
    private readonly ThemeCheckBox newMelonLoader = new() { Text = "New MelonLoader", Checked = true, AutoSize = true, Margin = new Padding(0, 10, 0, 14) };
    private readonly ThemeCheckBox fastResources = new() { Text = "FastResources", AutoSize = true, Margin = new Padding(22, 10, 0, 14) };
    private readonly ThemeButton launch = ActionButton("Launch", "Launch game");
    private readonly UpdateButton update = new() { Size = new Size(40, 40), Margin = Padding.Empty, Anchor = AnchorStyles.Left };
    private readonly Version? updateVersion;
    private CancellationTokenSource? probe;
    private readonly Button copy = ActionButton("Copy game files...", "Copy game files...");
    private readonly Button unpatch = ActionButton("Unpatch", "Unpatch");
    private readonly string settingsError = "";
    private string? currentGameVersion;
    private bool canUnpatch;
    private bool legacySession;
    private bool updatingMods;
    private bool busy;
    private bool changingMod;
    private bool modListAvailable;

    internal GuiLaunchAction? SelectedAction { get; private set; }
    internal LoaderMode SelectedLoader => newMelonLoader.Checked ? LoaderMode.Standalone : LoaderMode.Upstream;
    internal bool? EnableFastResources => !newMelonLoader.Checked || fastResources.Checked == FastResources.IsEnabled(root)
        ? null : fastResources.Checked;

    internal LauncherWindow(string root, bool canUpdateLauncher)
    {
        this.root = root;
        updateVersion = canUpdateLauncher ? typeof(LauncherWindow).Assembly.GetName().Version : null;
        theme = LauncherThemePreferences.Load(root);
        bool preferFastResources = false;
        try
        {
            var settings = ModLaunchSettings.Load(root);
            newMelonLoader.Checked = settings.LoaderMode == LoaderMode.Standalone;
            preferFastResources = settings.EnableFastResources;
            ApplyLoaderSelection();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            fastResources.Enabled = newMelonLoader.Enabled = false;
            fastResources.Checked = FastResources.IsEnabled(root);
            settingsError = details.Text = "Cannot read launcher settings. " + ex.Message;
            details.Visible = true;
        }
        Text = "SCPSL ModLaunch";
        Icon = LoadIcon();
        Font = new Font("Segoe UI", 10f);
        emphasisFont = new Font(Font, FontStyle.Bold);
        launch.Font = emphasisFont;
        launch.MinimumSize = new Size(112, 40);
        launch.TextImageRelation = TextImageRelation.ImageBeforeText;
        launch.AccessibleDescription = "Start with the selected loader and repair missing components.";
        toolTip.SetToolTip(launch, launch.AccessibleDescription);
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(612, 570);
        ClientSize = new Size(596, 600);
        AutoScaleMode = AutoScaleMode.Dpi;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 7 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var header = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 8) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(new Label { Text = "SCPSL ModLaunch", Font = new Font(Font.FontFamily, 21f, FontStyle.Bold), AutoSize = true, Margin = Padding.Empty }, 0, 0);
        header.Controls.Add(themeToggle, 1, 0);
        layout.Controls.Add(header, 0, 0);
        ConfigureSummary();
        layout.Controls.Add(summary, 0, 1);
        mutedLabels.Add(details);
        details.Margin = new Padding(0, 0, 0, 12);
        layout.Controls.Add(details, 0, 2);
        modCount.Font = emphasisFont;
        modCount.Margin = new Padding(0, 0, 0, 8);
        layout.Controls.Add(modCount, 0, 3);
        foreach (var column in ModColumns) mods.Columns.Add(column.Header, column.Width);
        layout.Controls.Add(mods, 0, 4);
        toolTip.SetToolTip(newMelonLoader, "Use the standalone loader and SCPSL.Modding. Clear to troubleshoot with upstream MelonLoader and the clean ModPatch player.");
        toolTip.SetToolTip(fastResources, "Enable background audio loading with New MelonLoader. Switching to upstream restores original audio files.");
        var options = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        options.Controls.AddRange([newMelonLoader, fastResources]);
        layout.Controls.Add(options, 0, 5);
        var actions = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        launch.Anchor = AnchorStyles.Left;
        copy.Anchor = unpatch.Anchor = AnchorStyles.Right;
        unpatch.Margin = Padding.Empty;
        actions.Controls.Add(launch, 0, 0);
        actions.Controls.Add(update, 1, 0);
        actions.Controls.Add(copy, 2, 0);
        actions.Controls.Add(unpatch, 3, 0);
        layout.Controls.Add(actions, 0, 6);
        // Keep the existing initial keyboard focus; the theme button remains reachable with Tab.
        header.TabIndex = layout.Controls.Count;
        Controls.Add(layout);
        ClientSizeChanged += (_, _) => details.MaximumSize = new Size(Math.Max(1, layout.ClientSize.Width - layout.Padding.Horizontal), 0);
        details.MaximumSize = new Size(ClientSize.Width - layout.Padding.Horizontal, 0);
        AcceptButton = launch;
        launch.EnabledChanged += (_, _) => ApplyLaunchStyle();
        DpiChanged += (_, _) => ApplyLaunchStyle();
        launch.Click += (_, _) => SelectAction(GuiLaunchAction.Launch);
        update.Click += (_, _) => SelectAction(GuiLaunchAction.UpdateAndLaunch);
        unpatch.Click += (_, _) => SelectAction(GuiLaunchAction.Restore);
        copy.Click += async (_, _) =>
        {
            probe?.Cancel();
            if (GameCopyWindow.ChooseAndCopy(root, this) && newMelonLoader.Enabled) ApplyLoaderSelection();
            await RefreshAsync();
        };
        newMelonLoader.Click += (_, _) =>
        {
            if (!SavePreference(newMelonLoader)) return;
            ApplyLoaderSelection();
            _ = ProbeAsync();
        };
        fastResources.Click += (_, _) => SavePreference(fastResources);
        void ApplyLoaderSelection()
        {
            fastResources.Enabled = newMelonLoader.Checked;
            fastResources.Checked = newMelonLoader.Checked && FastResources.GetLaunchSelection(root, preferFastResources).Checked;
        }
        bool SavePreference(CheckBox option)
        {
            try
            {
                var settings = ModLaunchSettings.Load(root);
                if (option == newMelonLoader) settings.LoaderMode = SelectedLoader;
                else settings.EnableFastResources = option.Checked;
                settings.Save(root);
                preferFastResources = settings.EnableFastResources;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                option.Checked = !option.Checked;
                MessageBox.Show(this, ex.Message, "Could not save launcher preference", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }
        themeToggle.Click += (_, _) =>
        {
            theme = theme == LauncherTheme.Dark ? LauncherTheme.Light : LauncherTheme.Dark;
            ApplyTheme();
            if (!LauncherThemePreferences.TrySave(root, theme))
            {
                const string message = "This theme could not be saved and applies only to this window.";
                themeToggle.AccessibleDescription = message;
                toolTip.SetToolTip(themeToggle, themeToggle.AccessibleName + Environment.NewLine + message);
            }
        };
        mods.ItemCheck += ChangeMod;
        mods.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || busy) return;
            var hit = mods.HitTest(e.Location);
            if (hit.Item is { } item && !hit.Location.HasFlag(ListViewHitTestLocations.StateImage))
                item.Checked = !item.Checked;
        };
        mods.DrawColumnHeader += DrawModColumnHeader;
        mods.DrawItem += (_, e) => e.DrawDefault = true;
        mods.DrawSubItem += (_, e) => e.DrawDefault = true;
        Shown += async (_, _) => await RefreshAsync();
        // Read-only inspection must not prevent closing the window; an in-flight rename must finish.
        FormClosing += (_, e) => { if (changingMod) e.Cancel = true; };
        ApplyTheme();
        SetBusy(true);
    }

    internal static Icon LoadIcon()
    {
        using var stream = typeof(LauncherWindow).Assembly.GetManifestResourceStream("SCPSL.ModLaunch.Icon.ico")!;
        using var icon = new Icon(stream);
        return (Icon)icon.Clone();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            probe?.Cancel();
            toolTip.Dispose();
            var image = launch.Image;
            launch.Image = null;
            image?.Dispose();
        }
        base.Dispose(disposing);
        if (disposing) emphasisFont?.Dispose();
    }

    private void ConfigureSummary()
    {
        for (int column = 0; column < summary.ColumnCount; column++)
            summary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / summary.ColumnCount));
        for (int row = 0; row < summary.RowCount; row++)
            summary.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var directory = new Label { Text = root };
        var launcherVersion = typeof(LauncherWindow).Assembly.GetName().Version;
        var launcherVersionValue = new Label { Text = launcherVersion?.ToString(launcherVersion.Revision > 0 ? 4 : 3) ?? "—" };
        AddField("Current directory", directory, 0, 0, 6);
        toolTip.SetToolTip(directory, root);
        AddField("Patch state", patchStateValue, 0, 2, 3);
        AddField("Game version", gameVersionValue, 3, 2, 3);
        AddField("MelonLoader", melonVersionValue, 0, 4, 2);
        AddField("ModPatch", modPatchVersionValue, 2, 4, 2);
        AddField("ModLaunch", launcherVersionValue, 4, 4, 2);

        void AddField(string name, Label value, int column, int row, int width)
        {
            var label = new Label
            {
                Text = name, AutoSize = true, Margin = new Padding(0, row == 0 ? 0 : 8, 8, 0)
            };
            mutedLabels.Add(label);
            value.AutoEllipsis = true;
            value.Font = emphasisFont;
            value.AccessibleName = name;
            value.UseMnemonic = false;
            value.Dock = DockStyle.Top;
            value.Height = emphasisFont.Height + 2;
            value.Margin = new Padding(0, 1, 8, 0);
            summary.Controls.Add(label, column, row);
            summary.SetColumnSpan(label, width);
            summary.Controls.Add(value, column, row + 1);
            summary.SetColumnSpan(value, width);
        }
    }

    private void ApplyTheme()
    {
        var palette = ThemePalette.For(theme);
        SuspendLayout();
        try
        {
            ApplyColors(this, palette.Window);
            foreach (var label in mutedLabels) label.ForeColor = palette.MutedText;
            mods.BackColor = palette.Control;
            mods.OwnerDraw = theme == LauncherTheme.Dark && !SystemInformation.HighContrast;
            foreach (ListViewItem item in mods.Items) ApplyCompatibilityStyle(item, palette);
            ApplyLaunchStyle();
            fastResources.FlatStyle = newMelonLoader.FlatStyle = SystemInformation.HighContrast ? FlatStyle.Standard : FlatStyle.Flat;
            fastResources.UseVisualStyleBackColor = newMelonLoader.UseVisualStyleBackColor = SystemInformation.HighContrast;
            fastResources.DisabledTextColor = newMelonLoader.DisabledTextColor = palette.MutedText;
            update.Palette = palette;
            themeToggle.ShowSun = theme == LauncherTheme.Dark;
            themeToggle.AccessibleName = themeToggle.ShowSun ? "Switch to light theme" : "Switch to dark theme";
            themeToggle.AccessibleDescription = "Change the launcher theme and remember the selection.";
            toolTip.SetToolTip(themeToggle, themeToggle.AccessibleName);
        }
        finally { ResumeLayout(); }
        Invalidate(true);

        void ApplyColors(Control control, Color background)
        {
            if (control == summary) background = palette.Control;
            control.BackColor = background;
            control.ForeColor = palette.Text;
            if (control is ThemeButton button)
            {
                button.FlatStyle = SystemInformation.HighContrast ? FlatStyle.Standard : FlatStyle.Flat;
                button.BackColor = SystemInformation.HighContrast ? SystemColors.Control : palette.Control;
                button.ForeColor = SystemInformation.HighContrast ? SystemColors.ControlText : palette.Text;
                button.UseVisualStyleBackColor = SystemInformation.HighContrast;
                button.DisabledTextColor = palette.MutedText;
                button.FlatAppearance.BorderColor = palette.Border;
                button.FlatAppearance.MouseOverBackColor = palette.Hover;
                button.FlatAppearance.MouseDownBackColor = palette.Pressed;
            }
            foreach (Control child in control.Controls) ApplyColors(child, background);
        }
    }

    private void ApplyCompatibilityStyle(ListViewItem item, ThemePalette palette)
    {
        if (item.Tag is not ModEntry entry) return;
        var supportedVersion = item.SubItems[SupportedVersionIndex];
        bool? compatible = entry.Metadata.SupportsGameVersion(currentGameVersion);
        supportedVersion.ForeColor = compatible switch
        {
            true => palette.Compatible,
            false => palette.Incompatible,
            null => palette.Text
        };
        supportedVersion.Font = compatible == false ? emphasisFont : mods.Font;
    }

    private void DrawModColumnHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        var palette = ThemePalette.For(theme);
        using var background = new SolidBrush(palette.Window);
        using var border = new Pen(palette.Border);
        e.Graphics.FillRectangle(background, e.Bounds);
        e.Graphics.DrawLine(border, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right - 1, e.Bounds.Bottom - 1);
        e.Graphics.DrawLine(border, e.Bounds.Right - 1, e.Bounds.Top, e.Bounds.Right - 1, e.Bounds.Bottom - 1);

        int inset = Math.Max(4, DeviceDpi / 16);
        if (e.Bounds.Width <= 2 * inset) return;
        var textBounds = Rectangle.Inflate(e.Bounds, -inset, 0);
        TextRenderer.DrawText(e.Graphics, e.Header?.Text, e.Font, textBounds, palette.Text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    private void ApplyLaunchStyle()
    {
        var palette = ThemePalette.For(theme);
        bool highContrast = SystemInformation.HighContrast;
        launch.FlatStyle = highContrast ? FlatStyle.Standard : FlatStyle.Flat;
        launch.BackColor = highContrast ? SystemColors.Control : launch.Enabled ? Color.FromArgb(43, 101, 185) : palette.Control;
        launch.ForeColor = highContrast ? SystemColors.ControlText : launch.Enabled ? Color.White : palette.MutedText;
        launch.UseVisualStyleBackColor = highContrast;
        launch.FlatAppearance.BorderColor = highContrast ? SystemColors.WindowText : launch.Enabled ? Color.FromArgb(36, 86, 160) : palette.Border;
        launch.FlatAppearance.MouseOverBackColor = Color.FromArgb(53, 116, 200);
        launch.FlatAppearance.MouseDownBackColor = Color.FromArgb(36, 86, 160);
        launch.DisabledTextColor = palette.MutedText;

        // A vector-drawn play symbol avoids font/emoji dependencies and scales with the window DPI.
        int size = Math.Max(16, (int)Math.Round(16f * DeviceDpi / 96f));
        var play = new Bitmap(size, size);
        play.SetResolution(DeviceDpi, DeviceDpi);
        using (var graphics = Graphics.FromImage(play))
        using (var brush = new SolidBrush(launch.Enabled || highContrast ? launch.ForeColor : palette.MutedText))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.FillPolygon(brush, [new PointF(size * 0.25f, size * 0.125f),
                new PointF(size * 0.875f, size * 0.5f), new PointF(size * 0.25f, size * 0.875f)]);
        }
        var previous = launch.Image;
        launch.Image = play;
        previous?.Dispose();
    }

    private async Task ProbeAsync()
    {
        probe?.Cancel();
        using var request = new CancellationTokenSource();
        probe = request;
        var mode = SelectedLoader;
        Display(new(UpdateState.Checking, "Checking for updates…"));
        try
        {
            using var http = Program.CreateClient(TimeSpan.FromSeconds(12));
            var status = await Task.Run(() => UpdateProbe.CheckAsync(root, mode, updateVersion, http, request.Token), request.Token);
            Display(status);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Display(new(UpdateState.Warning, "Could not check for updates. " + ex.Message)); }
        finally { if (probe == request) probe = null; }

        void Display(UpdateStatus status)
        {
            if (IsDisposed || request.IsCancellationRequested || probe != request) return;
            update.SetState(status.State);
            update.Enabled = launch.Enabled && status.State != UpdateState.Checking;
            update.AccessibleName = "Update and launch";
            update.AccessibleDescription = status.Details;
            toolTip.SetToolTip(update, update.AccessibleName + Environment.NewLine + status.Details);
        }
    }

    private async Task RefreshAsync()
    {
        canUnpatch = modListAvailable = false;
        SetBusy(true);
        _ = ProbeAsync();
        try
        {
            var overview = await Task.Run(() => LauncherInspection.InspectInstallation(root));
            if (IsDisposed) return;
            canUnpatch = overview.CanUnpatch;
            legacySession = overview.HasLegacySession;
            currentGameVersion = overview.GameVersion;
            patchStateValue.Text = overview.PatchState;
            gameVersionValue.Text = currentGameVersion ?? "—";
            melonVersionValue.Text = overview.MelonLoaderVersion ?? "—";
            modPatchVersionValue.Text = overview.ModPatchVersion ?? "—";
            details.Text = string.Join(Environment.NewLine, overview.Details.Prepend(settingsError).Where(line => line.Length != 0));
            details.Visible = details.Text.Length != 0;

            var entries = await Task.Run(() => ModCatalog.Read(root));
            if (IsDisposed) return;
            var palette = ThemePalette.For(theme);
            updatingMods = true;
            mods.BeginUpdate();
            try
            {
                mods.Items.Clear();
                foreach (var entry in entries)
                {
                    var item = new ListViewItem(ModColumns.Select(column => column.GetText(entry) ?? string.Empty).ToArray())
                    {
                        Tag = entry,
                        Checked = entry.Enabled,
                        UseItemStyleForSubItems = false
                    };
                    ApplyCompatibilityStyle(item, palette);
                    mods.Items.Add(item);
                }
            }
            finally
            {
                mods.EndUpdate();
                updatingMods = false;
            }
            modListAvailable = true;
            UpdateModCount();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (IsDisposed) return;
            modCount.Text = "Mods unavailable. " + ex.Message;
        }
        finally { if (!IsDisposed) SetBusy(false); }
    }

    private async void ChangeMod(object? sender, ItemCheckEventArgs e)
    {
        if (updatingMods) return;
        bool enabled = e.NewValue == CheckState.Checked;
        e.NewValue = e.CurrentValue;
        if (busy || mods.Items[e.Index] is not { Tag: ModEntry entry } item || enabled == entry.Enabled) return;
        changingMod = true;
        SetBusy(true);
        try
        {
            // Let ListView finish its current check notification before updating the row.
            await Task.Yield();
            var updated = await Task.Run(() => ModCatalog.SetEnabled(root, entry, enabled));
            if (IsDisposed) return;
            updatingMods = true;
            try
            {
                item.Tag = updated;
                item.Checked = updated.Enabled;
            }
            finally { updatingMods = false; }
            UpdateModCount();
        }
        catch (Exception ex)
        {
            if (!IsDisposed) MessageBox.Show(this, ex.Message, "Could not change mod", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { changingMod = false; if (!IsDisposed) SetBusy(false); }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        UseWaitCursor = value;
        mods.Enabled = !value && modListAvailable && !legacySession;
        launch.Enabled = !value && !legacySession;
        update.Enabled = launch.Enabled && update.State != UpdateState.Checking;
        copy.Enabled = !value && !legacySession;
        unpatch.Enabled = !value && canUnpatch && !legacySession;
    }

    private void UpdateModCount() => modCount.Text = $"Mods   {mods.CheckedItems.Count} / {mods.Items.Count} enabled";

    private void SelectAction(GuiLaunchAction action)
    {
        if (busy) return;
        try { GameProcessGuard.EnsureStopped(root); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Game is running", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        SelectedAction = action;
        probe?.Cancel();
        Close();
    }

    private static ThemeButton ActionButton(string text, string accessible) => new()
        {
            Text = text, AutoSize = true, MinimumSize = new Size(80, 36),
            Padding = new Padding(10, 0, 10, 0), Margin = new Padding(0, 0, 8, 0), AccessibleName = accessible
        };

    private sealed class ThemeCheckBox : CheckBox
    {
        internal Color DisabledTextColor { get; set; }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled || SystemInformation.HighContrast)
            {
                base.OnPaint(e);
                return;
            }
            // The disabled flat-style renderer paints black on the dark background.
            int side = LogicalToDeviceUnits(11), top = (Height - side) / 2;
            var box = new Rectangle(0, top, side, side);
            e.Graphics.Clear(BackColor);
            ControlPaint.DrawBorder(e.Graphics, box, DisabledTextColor, ButtonBorderStyle.Solid);
            if (Checked) ControlPaint.DrawMenuGlyph(e.Graphics, box, MenuGlyph.Checkmark, DisabledTextColor, BackColor);
            var text = Rectangle.FromLTRB(LogicalToDeviceUnits(16), 0, Width, Height);
            TextRenderer.DrawText(e.Graphics, Text, Font, text, DisabledTextColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    private class ThemeButton : Button
    {
        internal Color DisabledTextColor { get; set; }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled || SystemInformation.HighContrast)
            {
                base.OnPaint(e);
                return;
            }

            // The flat button renderer ignores ForeColor when disabled. Keep its text readable
            // using the same managed WinForms drawing primitives, without native theme APIs.
            e.Graphics.Clear(BackColor);
            ControlPaint.DrawBorder(e.Graphics, ClientRectangle, FlatAppearance.BorderColor, ButtonBorderStyle.Solid);
            var textBounds = new Rectangle(Padding.Left, Padding.Top,
                Math.Max(0, ClientSize.Width - Padding.Horizontal), Math.Max(0, ClientSize.Height - Padding.Vertical));
            var alignment = TextFormatFlags.HorizontalCenter;
            if (Image is not null)
            {
                int gap = Math.Max(4, DeviceDpi / 24);
                int textWidth = TextRenderer.MeasureText(e.Graphics, Text, Font).Width;
                int left = textBounds.Left + Math.Max(0, (textBounds.Width - Image.Width - gap - textWidth) / 2);
                e.Graphics.DrawImageUnscaled(Image, left, textBounds.Top + (textBounds.Height - Image.Height) / 2);
                int textLeft = left + Image.Width + gap;
                textBounds = new Rectangle(textLeft, textBounds.Top, Math.Max(0, textBounds.Right - textLeft), textBounds.Height);
                alignment = TextFormatFlags.Left;
            }
            TextRenderer.DrawText(e.Graphics, Text, Font, textBounds, DisabledTextColor,
                alignment | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.HidePrefix);
        }
    }

    private sealed class UpdateButton : ThemeButton
    {
        private readonly System.Windows.Forms.Timer spinner = new() { Interval = 40 };
        internal UpdateState State { get; private set; }
        internal ThemePalette Palette { get; set; } = ThemePalette.For(LauncherTheme.Dark);

        internal UpdateButton() => spinner.Tick += (_, _) => Invalidate();

        internal void SetState(UpdateState state)
        {
            State = state;
            spinner.Enabled = state == UpdateState.Checking;
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) spinner.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Color color = !Enabled ? DisabledTextColor : SystemInformation.HighContrast ? ForeColor : State switch
            {
                UpdateState.Current => Palette.Compatible,
                UpdateState.Warning => Palette.Incompatible,
                _ => Palette.Window.GetBrightness() < 0.5f ? Color.FromArgb(126, 181, 255) : Color.FromArgb(36, 86, 160)
            };
            var g = e.Graphics;
            var saved = g.Save();
            try
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TranslateTransform(ClientSize.Width / 2f, ClientSize.Height / 2f);
                float scale = Math.Min(ClientSize.Width, ClientSize.Height) / 40f;
                g.ScaleTransform(scale, scale);
                using var pen = new Pen(color, 2.3f)
                {
                    StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round,
                    LineJoin = System.Drawing.Drawing2D.LineJoin.Round
                };
                switch (State)
                {
                    case UpdateState.Checking:
                        g.DrawArc(pen, -9, -9, 18, 18, Environment.TickCount64 % 900 * 0.4f, 260);
                        break;
                    case UpdateState.Available:
                        g.DrawLine(pen, 0, -10, 0, 4);
                        g.DrawLines(pen, new Point[] { new(-6, -2), new(0, 4), new(6, -2) });
                        g.DrawLines(pen, new Point[] { new(-9, 6), new(-9, 9), new(9, 9), new(9, 6) });
                        break;
                    case UpdateState.Warning:
                        g.DrawPolygon(pen, new Point[] { new(0, -10), new(-11, 9), new(11, 9) });
                        g.DrawLine(pen, 0, -3, 0, 1);
                        g.DrawLine(pen, 0, 5, 0, 5.1f);
                        break;
                    case UpdateState.Current:
                        g.DrawLines(pen, new Point[] { new(-9, 0), new(-3, 6), new(9, -6) });
                        break;
                }
            }
            finally { g.Restore(saved); }
        }
    }

    private sealed class ThemeToggleButton : ThemeButton
    {
        internal bool ShowSun { get; set; }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var state = e.Graphics.Save();
            try
            {
                // Draw both symbols ourselves so Wine does not need an emoji or symbol font.
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                float size = Math.Min(ClientSize.Width, ClientSize.Height) * 0.5f;
                float x = (ClientSize.Width - size) / 2f, y = (ClientSize.Height - size) / 2f;
                using var pen = new Pen(Enabled ? ForeColor : DisabledTextColor, Math.Max(1.5f, size / 12f));
                if (ShowSun)
                {
                    e.Graphics.DrawEllipse(pen, x + size / 3, y + size / 3, size / 3, size / 3);
                    for (int ray = 0; ray < 8; ray++)
                    {
                        double angle = ray * Math.PI / 4;
                        float dx = (float)Math.Cos(angle), dy = (float)Math.Sin(angle);
                        e.Graphics.DrawLine(pen,
                            x + size / 2 + dx * size * 0.32f, y + size / 2 + dy * size * 0.32f,
                            x + size / 2 + dx * size * 0.5f, y + size / 2 + dy * size * 0.5f);
                    }
                }
                else
                {
                    using var moon = new System.Drawing.Drawing2D.GraphicsPath();
                    moon.AddArc(x, y, size, size, 45, 270);
                    moon.AddBezier(x + size * 0.8536f, y + size * 0.1464f,
                        x + size * 0.3f, y + size * 0.15f, x + size * 0.3f, y + size * 0.85f,
                        x + size * 0.8536f, y + size * 0.8536f);
                    moon.CloseFigure();
                    e.Graphics.DrawPath(pen, moon);
                }
            }
            finally { e.Graphics.Restore(state); }
        }
    }

    internal sealed record ThemePalette(Color Window, Color Control, Color Text, Color MutedText, Color Border, Color Hover, Color Pressed,
        Color Compatible, Color Incompatible)
    {
        internal static ThemePalette For(LauncherTheme theme)
        {
            if (SystemInformation.HighContrast)
                return new(SystemColors.Window, SystemColors.Window, SystemColors.WindowText, SystemColors.WindowText,
                    SystemColors.WindowText, SystemColors.Highlight, SystemColors.Highlight, SystemColors.WindowText, SystemColors.WindowText);
            return theme == LauncherTheme.Dark
                ? new(Color.FromArgb(24, 26, 31), Color.FromArgb(34, 37, 44), Color.FromArgb(235, 237, 242),
                    Color.FromArgb(172, 180, 194), Color.FromArgb(87, 96, 112), Color.FromArgb(48, 54, 65), Color.FromArgb(61, 70, 85),
                    Color.FromArgb(133, 217, 167), Color.FromArgb(255, 144, 153))
                : new(Color.FromArgb(248, 249, 252), Color.White, Color.FromArgb(30, 34, 42),
                    Color.FromArgb(88, 94, 104), Color.FromArgb(142, 150, 164), Color.FromArgb(231, 235, 242), Color.FromArgb(213, 220, 232),
                    Color.FromArgb(22, 101, 52), Color.FromArgb(180, 35, 44));
        }
    }
}
