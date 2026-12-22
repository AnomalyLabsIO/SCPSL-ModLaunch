using System.Diagnostics;
using System.Text;
using Tomlet;
using Tomlet.Models;

namespace SCPSL.ModLaunch.Core;

public sealed record LaunchArguments(string[] GameArguments, bool ManualBackup = false,
    bool Patch = false, bool ManualRestore = false, bool? CheckForUpdates = null, bool? EnableFastResources = null,
    LoaderMode? Loader = null)
{
    public UpdatePolicy Updates => CheckForUpdates switch
    {
        true => UpdatePolicy.Update, false => UpdatePolicy.Offline, null => UpdatePolicy.Repair
    };
}

public enum LauncherMode { Gui, Cli }

public static class LauncherEntryPoint
{
    public static LauncherMode ResolveMode(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0) return LauncherMode.Gui;
        bool gui = args.TakeWhile(argument => argument != "--").Contains("--modlaunch-gui", StringComparer.Ordinal);
        if (!gui) return LauncherMode.Cli;
        if (args.Length != 1)
            throw new ArgumentException("--modlaunch-gui cannot be combined with CLI options or game arguments.");
        return LauncherMode.Gui;
    }
}

public enum GuiLaunchAction { Launch, UpdateAndLaunch, Patch, Restore }

public static class GuiLaunchActions
{
    public static string[] ArgumentsFor(GuiLaunchAction action) => action switch
    {
        GuiLaunchAction.Launch => ["--modlaunch-cli"],
        GuiLaunchAction.UpdateAndLaunch => ["--modlaunch-cli", "--modlaunch-check-updates"],
        GuiLaunchAction.Patch => ["--modlaunch-backup", "--modlaunch-patch"],
        GuiLaunchAction.Restore => ["--modlaunch-restore"],
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown launcher action.")
    };
}

public static class GameArguments
{
    public static LaunchArguments Parse(string[] args)
    {
        _ = LauncherEntryPoint.ResolveMode(args);
        var forwarded = new List<string>();
        bool launcherModeOptions = true;
        bool backup = false, patch = false, restore = false;
        bool? checkForUpdates = null, fastResources = null;
        LoaderMode? loader = null;
        foreach (string arg in args)
        {
            if (arg == "--") launcherModeOptions = false;
            if (!launcherModeOptions)
            {
                forwarded.Add(arg);
                continue;
            }
            switch (arg)
            {
                case "--modlaunch-cli" or "--modlaunch-gui": break;
                case "--modlaunch-backup": backup = true; break;
                case "--modlaunch-patch": patch = true; break;
                case "--modlaunch-restore": restore = true; break;
                case string option when option.StartsWith("--modlaunch-loader=", StringComparison.Ordinal):
                    LoaderMode mode = option switch
                    {
                        "--modlaunch-loader=standalone" => LoaderMode.Standalone,
                        "--modlaunch-loader=upstream" => LoaderMode.Upstream,
                        _ => throw new ArgumentException("Use --modlaunch-loader=standalone or --modlaunch-loader=upstream.")
                    };
                    if (loader.HasValue && loader != mode) throw new ArgumentException("Conflicting loader options.");
                    loader = mode;
                    break;
                case "--modlaunch-fast-resources" or "--modlaunch-no-fast-resources":
                    bool apply = arg == "--modlaunch-fast-resources";
                    if (fastResources.HasValue && fastResources != apply)
                        throw new ArgumentException("Conflicting FastResources options.");
                    fastResources = apply;
                    break;
                case "--modlaunch-check-updates" or "--modlaunch-no-check-updates":
                    bool enabled = arg == "--modlaunch-check-updates";
                    if (checkForUpdates.HasValue && checkForUpdates != enabled)
                        throw new ArgumentException("Conflicting update options.");
                    checkForUpdates = enabled;
                    break;
                case "--modlaunch-repair" or "--modlaunch-launch" or "--modlaunch-recover-only" or
                    "--modlaunch-no-restore" or "--modlaunch-no-melonloader" or "--modlaunch-no-start":
                    throw new ArgumentException($"{arg} belongs to the retired staged launcher. Use --modlaunch-cli to launch, --modlaunch-backup --modlaunch-patch to patch, or --modlaunch-restore to restore. Recover any legacy session with the previous launcher.");
                default: forwarded.Add(arg); break;
            }
        }
        if (restore && (backup || patch || checkForUpdates.HasValue || forwarded.Count != 0))
            throw new ArgumentException("--modlaunch-restore is a standalone action.");
        if ((backup || patch) && forwarded.Count != 0)
            throw new ArgumentException("Backup and Patch do not accept game arguments.");
        if ((backup || patch || restore) && fastResources.HasValue)
            throw new ArgumentException("FastResources options apply to Launch only.");
        if (loader.HasValue && (restore || backup && !patch))
            throw new ArgumentException("Loader selection applies to Launch or Patch only.");
        return new LaunchArguments(forwarded.ToArray(), backup, patch, restore, checkForUpdates, fastResources, loader);
    }

    public static ProcessStartInfo StartInfo(string gameDirectory, string dotnetRoot, IEnumerable<string> args, bool preloadWind = false)
    {
        var psi = new ProcessStartInfo(FileOps.SafePath(gameDirectory, "SCPSL.exe")) { WorkingDirectory = gameDirectory, UseShellExecute = false };
        foreach (string argument in args) psi.ArgumentList.Add(argument);
        psi.Environment["DOTNET_ROOT_X64"] = dotnetRoot;
        psi.Environment["DOTNET_ROOT"] = dotnetRoot;
        if (preloadWind) psi.Environment["SCPSL_PRELOAD_WIND"] = "1";
        else psi.Environment.Remove("SCPSL_PRELOAD_WIND");
        return psi;
    }
}

public static class LoaderConfig
{
    public static void Update(string path, string dotnetRoot)
        => Update(path, HostRuntime.ResolveFromRoot(dotnetRoot));

    public static void Update(string path, HostRuntimeInfo runtime, bool migrateLegacyOfflineSetting = false)
    {
        FileOps.RejectLink(path);
        TomlDocument document = File.Exists(path) ? TomlParser.ParseFile(path) : new TomlParser().Parse("");
        Set(document, "console", "hide_console", TomlBoolean.False);
        if (migrateLegacyOfflineSetting && document.TryGetValue("unityengine", out var value) && value is TomlTable engine &&
            engine.TryGetValue("force_offline_generation", out var offline) && offline is TomlBoolean { Value: true })
            Set(document, "unityengine", "force_offline_generation", TomlBoolean.False);
        // MelonLoader expands a DLL override back to the runtime root, then loads
        // the first hostfxr it finds. Limit that scan to the selected .NET 6 version
        // so older side-by-side hosts cannot trigger a runtime install/download.
        string hostFxrDirectory = Path.GetDirectoryName(runtime.HostFxrPath)
            ?? throw new InvalidDataException("The selected hostfxr has no parent directory.");
        Set(document, "loader", "hostfxr_path_override", new TomlString(hostFxrDirectory));
        byte[] updated = Encoding.UTF8.GetBytes(document.SerializedValue);
        if (!File.Exists(path) || !updated.AsSpan().SequenceEqual(File.ReadAllBytes(path)))
            FileOps.WriteBytes(path, updated);
    }

    private static void Set(TomlDocument document, string section, string key, TomlValue value)
    {
        TomlTable table;
        if (document.ContainsKey(section)) table = document.GetSubTable(section);
        else { table = new TomlTable(); document.PutValue(section, table); }
        table.ForceNoInline = true;
        if (table.TryGetValue(key, out var old))
        {
            value.Comments.PrecedingComment = old.Comments.PrecedingComment;
            value.Comments.InlineComment = old.Comments.InlineComment;
        }
        table.PutValue(key, value);
    }
}

public sealed class DirectoryLock : IDisposable
{
    private readonly FileStream stream;
    public DirectoryLock(string gameDirectory)
    {
        string cache = FileOps.SafePath(gameDirectory, ".modlaunch");
        Directory.CreateDirectory(cache);
        string path = FileOps.SafePath(cache, "session.lock");
        try { stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("Another SCPSL-ModLaunch session is using this game directory.", ex); }
    }
    public void Dispose() => stream.Dispose();
}

public static class GameProcessGuard
{
    public static void EnsureStopped(string gameDirectory)
    {
        string target = Path.GetFullPath(Path.Combine(gameDirectory, "SCPSL.exe"));
        foreach (var process in new[] { "SCPSL", "SCPSL.FastResources", "SCPSL-ModLaunch.ModPatch.Headless", "SCPSL ModPatch", "SCPSL.ModPatch.Cli", "Cpp2IL" }.SelectMany(Process.GetProcessesByName))
        {
            using (process)
            {
                try
                {
                    if (process.HasExited) continue;
                    string? image = process.MainModule?.FileName;
                    if (image == null || string.Equals(Path.GetFullPath(image), target, StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFullPath(image).StartsWith(Path.GetFullPath(gameDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("SCP:SL or its preparation helper is still running from this directory. Close it before preparation or recovery.");
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    throw new IOException("A running SCP:SL process could not be inspected. Close it before preparation or recovery.", ex);
                }
                catch (InvalidOperationException) { /* Process exited during inspection. */ }
            }
        }
    }
}
