using SCPSL.ModLaunch.Core;

namespace SCPSL.ModLaunch;

internal sealed class GameCopyWindow : Form
{
    internal static bool ChooseAndCopy(string destination, LauncherWindow? launcher = null)
    {
        using var cancellation = new CancellationTokenSource();
        using var window = new GameCopyWindow(destination, cancellation, refresh: launcher != null);
        return window.ShowDialog(launcher) == DialogResult.OK;
    }

    private GameCopyWindow(string destination, CancellationTokenSource cancellation, bool refresh)
    {
        var palette = LauncherWindow.ThemePalette.For(LauncherThemePreferences.Load(destination));
        Icon = LauncherWindow.LoadIcon();
        Text = "Copy SCP: Secret Laboratory";
        StartPosition = refresh ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10f);
        BackColor = palette.Window;
        ForeColor = palette.Text;
        ClientSize = new Size(480, 162);
        var status = new Label { Text = "Choose SCPSL.exe to copy the game here.", Bounds = new Rectangle(20, 17, 440, 24) };
        var bar = new ProgressBar { Bounds = new Rectangle(20, 47, 440, 18), Style = ProgressBarStyle.Marquee, Visible = false };
        var file = new Label
        {
            Text = destination, Bounds = new Rectangle(20, 74, 440, 24), ForeColor = palette.MutedText,
            AutoEllipsis = true, UseMnemonic = false
        };
        var cancel = new Button { Text = "Cancel", Bounds = new Rectangle(365, 110, 95, 32), BackColor = palette.Control };
        Controls.AddRange([status, bar, file, cancel]);
        CancelButton = cancel;
        bool copying = false;
        FormClosing += (_, e) =>
        {
            if (!copying) return;
            e.Cancel = true;
            cancel.Enabled = false;
            status.Text = "Cancelling copy…";
            cancellation.Cancel();
        };
        void UpdateProgress(GameCopyProgress p)
        {
            if (!copying || cancellation.IsCancellationRequested) return;
            file.Text = p.FileName;
            if (p.Status != null)
            {
                bar.Style = ProgressBarStyle.Marquee;
                status.Text = p.Status;
                return;
            }
            bar.Style = ProgressBarStyle.Continuous;
            bar.Value = p.Total == 0 ? 100 : (int)(100.0 * p.Copied / p.Total);
            status.Text = $"Copying game files… {bar.Value}%  ({p.Copied / 1048576d:N0} of {p.Total / 1048576d:N0} MiB)";
        }
        Shown += async (_, _) =>
        {
            DialogResult result = DialogResult.Cancel;
            try
            {
                using var picker = new OpenFileDialog
                {
                    Title = "Choose a game install to copy here",
                    Filter = "SCP: Secret Laboratory|SCPSL.exe",
                    FileName = "SCPSL.exe",
                    CheckFileExists = true,
                    RestoreDirectory = true
                };
                if (GameCopySource.Find(destination) is { } directory) picker.InitialDirectory = directory;
                if (picker.ShowDialog(this) != DialogResult.OK)
                {
                    DialogResult = DialogResult.Cancel;
                    return;
                }
                string source = picker.FileName;
                copying = true;
                status.Text = "Checking game files…";
                bar.Visible = true;
                var progress = new Progress<GameCopyProgress>(UpdateProgress);
                int modified = await Task.Run(async () => refresh
                    ? await GameInstallCopy.RefreshAsync(source, destination, progress, cancellation.Token)
                    : GameInstallCopy.Copy(source, destination, progress, cancellation.Token));
                copying = false;
                cancel.Enabled = false;
                status.Text = "Copy complete";
                file.Text = "";
                bar.Style = ProgressBarStyle.Continuous;
                bar.Value = 100;
                try { GameCopySource.Remember(destination, source); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
                {
                    MessageBox.Show(this, ex.Message, "Could not save the game folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                MessageBox.Show(this, modified == 1 ? "1 file modified." : $"{modified:N0} files modified.",
                    "Copy complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
                result = DialogResult.OK;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "Could not copy the game", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            copying = false;
            DialogResult = result;
        };
    }
}
