using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;

namespace SCPSL.ModLaunch;

internal static class Program
{
    private const string GuiAction = "MODLAUNCH_GUI_ACTION";
    private const string LiveGameWarning = "Live game directory detected. It is recommended to run mods in a separate copy of the game. Are you sure you want to continue?";
    private static readonly object LogGate = new();
    private static StreamWriter? logFile;

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            NativeSystemLibraries.Initialize();
            if (args.FirstOrDefault() == PersistentInstallation.WorkerArgument)
                return ModPatch.Headless.Program.RunPatchLiveAsync(args).GetAwaiter().GetResult();
            bool gui = LauncherEntryPoint.ResolveMode(args) == LauncherMode.Gui;
            string executable = ExecutablePath();
            // The GUI already checked this exact installation. Consume the handoff before starting any children.
            bool guiAction = !gui && Environment.GetEnvironmentVariable(GuiAction) == executable;
            if (guiAction) Environment.SetEnvironmentVariable(GuiAction, null);
            else if (!PrepareStartup(executable, gui)) return gui ? 0 : 1;
            if (gui) return RunGui(executable);
            bool interactiveConsole = NativeConsole.Initialize();
            return RunCliAsync(args, interactiveConsole, guiAction).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            if (DialogsEnabled) Dialog("SCPSL-ModLaunch", ex.Message);
            else Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static bool PrepareStartup(string executable, bool gui)
    {
        bool live = LauncherInstallation.IsLiveGamePath(executable);
        if (live && !DialogsEnabled) throw new IOException(LiveGameWarning);
        if (gui || DialogsEnabled) ApplicationConfiguration.Initialize();
        if (live && MessageBox.Show(LiveGameWarning, "SCPSL ModLaunch", MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
        if (!DialogsEnabled) return true;
        string root = LauncherInstallation.ResolveGameDirectory(executable, requireGameFiles: false);
        if (LauncherInstallation.HasGameOrRecovery(root)) return true;
        if (LauncherInstallation.IsLauncherOnly(root)) return GameCopyWindow.ChooseAndCopy(root);
        MessageBox.Show(LauncherInstallation.PlacementMessage, "SCPSL ModLaunch", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return false;
    }

    private static int RunGui(string executable)
    {
        string root = LauncherInstallation.ResolveGameDirectory(executable);
        GuiLaunchAction? action;
        LoaderMode loader;
        bool? enableFastResources;
        using (var directoryLock = new DirectoryLock(root))
        {
            using var window = new LauncherWindow(root, CanUpdateLauncher(root, executable));
            Application.Run(window);
            action = window.SelectedAction;
            loader = window.SelectedLoader;
            enableFastResources = window.EnableFastResources;
        }
        if (action is null) return 0;
        var start = new ProcessStartInfo(executable) { WorkingDirectory = root, UseShellExecute = false };
        foreach (string argument in GuiLaunchActions.ArgumentsFor(action.Value)) start.ArgumentList.Add(argument);
        if (action is GuiLaunchAction.Launch or GuiLaunchAction.UpdateAndLaunch)
        {
            start.ArgumentList.Add(loader == LoaderMode.Standalone ? "--modlaunch-loader=standalone" : "--modlaunch-loader=upstream");
            if (enableFastResources.HasValue)
                start.ArgumentList.Add(enableFastResources.Value ? "--modlaunch-fast-resources" : "--modlaunch-no-fast-resources");
        }
        start.Environment[GuiAction] = executable;
        using var process = Process.Start(start) ?? throw new IOException("Could not start the selected launcher action.");
        return 0;
    }

    private static bool CanUpdateLauncher(string root, string executable) =>
        string.Equals(executable, FileOps.SafePath(root, LauncherInstallation.ExecutableName), StringComparison.OrdinalIgnoreCase);

    internal static HttpClient CreateClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SCPSL-ModLaunch/" + typeof(Program).Assembly.GetName().Version!.ToString(3));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    private static async Task<int> RunCliAsync(string[] args, bool interactiveConsole, bool guiAction)
    {
        using var cancellation = new CancellationTokenSource();
        bool fromGui = guiAction && DialogsEnabled && !Console.IsInputRedirected && !Console.IsOutputRedirected;
        bool gameStarted = false;
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            if (gameStarted) Log("Close SCP:SL to finish. The modded installation will remain active.");
            else cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            LaunchArguments arguments = GameArguments.Parse(args);
            string executable = ExecutablePath();
            string root = LauncherInstallation.ResolveGameDirectory(executable, requireGameFiles: false);
            var backup = new GameFileBackup(root);
            backup.EnsureIdle();
            _ = LauncherInstallation.ResolveGameDirectory(executable);
            using var directoryLock = new DirectoryLock(root);
            backup.EnsureIdle();
            string cache = FileOps.SafePath(root, ".modlaunch");
            string logPath = FileOps.SafePath(cache, $"logs/{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            using var writer = new StreamWriter(logPath) { AutoFlush = true };
            lock (LogGate) logFile = writer;
            try
            {
                var launcherVersion = Assembly.GetExecutingAssembly().GetName().Version!;
                Log($"SCPSL-ModLaunch {launcherVersion.ToString(launcherVersion.Revision > 0 ? 4 : 3)}");
                var resources = new FastResources(root, Log);
                using var http = CreateClient(Timeout.InfiniteTimeSpan);
                var tools = new PersistentTools(cache, http, Log);
                if (arguments.ManualRestore)
                {
                    bool restored = backup.Restore(paths => Confirm("Restore game files",
                        "Restore the retained originals over these changed or missing files?\n\n" + string.Join("\n", paths),
                        "RESTORE", fromGui, interactiveConsole));
                    if (restored) await resources.UninstallAsync(cancellation.Token, tools);
                    Log(restored ? "Original files restored and verified." : "Restore cancelled.");
                    return restored ? 0 : 1;
                }
                if (arguments.ManualBackup && !arguments.Patch)
                {
                    backup.Create();
                    Log("Game backup verified.");
                    return 0;
                }

                var mode = arguments.Loader ?? ModLaunchSettings.Load(root).LoaderMode;
                if (mode == LoaderMode.Upstream && arguments.EnableFastResources == true)
                    throw new ArgumentException("FastResources requires New MelonLoader.");
                Log($"Loader: {mode}. Updates: {arguments.Updates}.");
                var installation = new PersistentInstallation(root, tools, executable, Log)
                {
#if DEBUG
                    SimulatePatchFailure = arguments.SimulatePatchFailure,
                    SimulateMissingLayer = arguments.SimulateMissingLayer
#endif
                };
                var fallback = await installation.PrepareAsync(arguments.Patch, createBackup: !arguments.Patch || arguments.ManualBackup,
                    mode, arguments.Updates, conflict => Confirm("ModPatch update conflict",
                        "Replace these locally changed tools with the upstream versions?\n\n" + conflict,
                        "UPDATE", fromGui, interactiveConsole), cancellation.Token);
                if (arguments.Patch)
                {
                    Log("In-place Patch complete. Launch will complete the loader installation.");
                    return 0;
                }
                LauncherUpdater? updater = null;
                if (arguments.Updates == UpdatePolicy.Update && CanUpdateLauncher(root, executable))
                {
                    try { updater = new LauncherUpdater(root, executable, launcherVersion, Log); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    { Log("Launcher update unavailable: " + ex.Message); }
                }
                using (updater)
                {
                    if (updater != null) await updater.CheckAsync();
                    cancellation.Token.ThrowIfCancellationRequested();
                    backup.EnsureIdle();
                    bool preloadWind = mode == LoaderMode.Standalone && await resources.PrepareLaunchAsync(arguments.EnableFastResources, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    var start = GameArguments.StartInfo(root, HostRuntime.Resolve().DotnetRoot, arguments.GameArguments, preloadWind,
                        skipPatch: fallback != null);
                    backup.VerifyLaunch(Log, mode, fallback);
                    using var game = Process.Start(start)
                        ?? throw new IOException("SCP:SL could not be started.");
                    gameStarted = true;
                    Log("SCP:SL is running.");
                    await game.WaitForExitAsync(CancellationToken.None);
                    Log($"SCP:SL exited with code {game.ExitCode}.");
                    gameStarted = false;
                    updater?.TryApplyPending();
                    if (fallback != null && game.ExitCode != 0)
                        throw new IOException($"SCP:SL exited with code {game.ExitCode} during runtime fallback. See the MelonLoader and ModLaunch logs.");
                }
                return 0;
            }
            catch (Exception ex) { return ReportError(ex, fromGui); }
            finally { lock (LogGate) logFile = null; }
        }
        catch (Exception ex) { return ReportError(ex, fromGui); }
        finally { Console.CancelKeyPress -= cancelHandler; }
    }

    private static int ReportError(Exception ex, bool fromGui)
    {
        string message = ex is OperationCanceledException ? "Preparation cancelled." : ex.Message;
        Log(message);
        if (fromGui || ex is PatchFallbackUnavailableException && DialogsEnabled) Dialog("SCPSL-ModLaunch", message);
        return 1;
    }

    private static bool Confirm(string title, string message, string keyword, bool fromGui, bool interactiveConsole)
    {
        if (fromGui)
            return MessageBox.Show(message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        if (!interactiveConsole || Console.IsInputRedirected || Console.IsOutputRedirected || !Environment.UserInteractive)
            throw new IOException(title + " requires confirmation.\n" + message);
        Console.WriteLine(message);
        Console.Write($"Type {keyword} to confirm: ");
        return Console.ReadLine() == keyword;
    }

    private static string ExecutablePath() => Environment.ProcessPath ?? throw new IOException("Cannot locate SCPSL-ModLaunch.exe.");
    private static bool DialogsEnabled => OperatingSystem.IsWindows() && Environment.UserInteractive &&
        Environment.GetEnvironmentVariable("MODLAUNCH_NO_DIALOG") != "1";

    private static void Log(string message)
    {
        lock (LogGate)
        {
            Console.WriteLine(message);
            try { logFile?.WriteLine($"{DateTime.UtcNow:O} {message}"); }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
        }
    }

    private static void Dialog(string title, string message)
    {
        _ = MessageBoxW(IntPtr.Zero, message, title, 0x10u);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr parent, string text, string caption, uint type);
}
