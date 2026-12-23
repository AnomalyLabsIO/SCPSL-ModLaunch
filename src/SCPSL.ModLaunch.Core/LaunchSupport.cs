using System.Diagnostics;
using System.Text;
using Tomlet;
using Tomlet.Models;

namespace SCPSL.ModLaunch.Core;

public sealed record LaunchArguments(string[] GameArguments, bool ManualBackup = false,
    bool Patch = false, bool ManualRestore = false, bool? CheckForUpdates = null, bool? EnableFastResources = null,
    LoaderMode? Loader = null)
{
#if DEBUG
    public bool SimulatePatchFailure { get; init; }
    public bool SimulateMissingLayer { get; init; }
#endif
    public LoaderMode ResolveLoader(ModLaunchSettings settings)
    {
        var mode = Loader ?? settings.LoaderMode;
        if (mode == LoaderMode.Upstream && EnableFastResources == true)
            throw new ArgumentException("FastResources requires standalone MelonLoader.");
        return mode;
    }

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
    private const string SkipPatch = "--skip-patch";

    public static LaunchArguments Parse(string[] args)
    {
        _ = LauncherEntryPoint.ResolveMode(args);
        var forwarded = new List<string>();
        bool launcherModeOptions = true;
        bool backup = false, patch = false, restore = false;
#if DEBUG
        bool failPatch = false, noLayer = false;
#endif
        bool? checkForUpdates = null, fastResources = null;
        LoaderMode? loader = null;
        foreach (string token in args)
        {
            // Reserved for ModLaunch, even after the game argument separator.
            if (token == SkipPatch) continue;
            if (token == "--") launcherModeOptions = false;
            if (!launcherModeOptions)
            {
                forwarded.Add(token);
                continue;
            }
            string arg = ExpandAlias(token);
            switch (arg)
            {
                case "--modlaunch-cli" or "--modlaunch-gui": break;
                case "--modlaunch-backup": backup = true; break;
#if DEBUG
                case "--modlaunch-dev-patch-fail": failPatch = true; break;
                case "--modlaunch-dev-no-layer": noLayer = true; break;
#endif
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
        var result = new LaunchArguments(forwarded.ToArray(), backup, patch, restore, checkForUpdates, fastResources, loader);
#if DEBUG
        if ((backup || patch || restore) && (failPatch || noLayer))
            throw new ArgumentException("Patch failure simulation applies to Launch only.");
        result = result with { SimulatePatchFailure = failPatch, SimulateMissingLayer = noLayer };
#endif
        return result;
    }

    private static string ExpandAlias(string token)
    {
        int equals = token.IndexOf('=');
        string name = equals < 0 ? token : token[..equals];
        if (name is not ("--new-melonloader" or "--fast-resources")) return token;
        if (equals < 0 || !bool.TryParse(token.AsSpan(equals + 1), out bool enabled))
            throw new ArgumentException($"Use {name}=true or {name}=false.");
        if (name == "--new-melonloader")
            return enabled ? "--modlaunch-loader=standalone" : "--modlaunch-loader=upstream";
        return enabled ? "--modlaunch-fast-resources" : "--modlaunch-no-fast-resources";
    }

    public static ProcessStartInfo StartInfo(string gameDirectory, string dotnetRoot, IEnumerable<string> args,
        bool preloadWind = false, bool skipPatch = false)
    {
        var psi = new ProcessStartInfo(FileOps.SafePath(gameDirectory, "SCPSL.exe")) { WorkingDirectory = gameDirectory, UseShellExecute = false };
        if (skipPatch) psi.ArgumentList.Add(SkipPatch);
        foreach (string argument in args)
            if (argument != SkipPatch) psi.ArgumentList.Add(argument);
        if (skipPatch)
        {
            ValidateLoaderArguments(psi.ArgumentList, gameDirectory);
            psi.Environment.Remove("MELONLOADER_LOADED");
        }
        psi.Environment["DOTNET_ROOT_X64"] = dotnetRoot;
        psi.Environment["DOTNET_ROOT"] = dotnetRoot;
        if (preloadWind) psi.Environment["SCPSL_PRELOAD_WIND"] = "1";
        else psi.Environment.Remove("SCPSL_PRELOAD_WIND");
        return psi;
    }

    private static void ValidateLoaderArguments(IList<string> args, string gameDirectory)
    {
        // Match Bootstrap.ArgParser. A flag is defined regardless of its value.
        // Only the first basedir is used, and only when the directory exists.
        bool foundBase = false;
        for (int i = 0; i < args.Count; i++)
        {
            string token = args[i];
            if (!token.StartsWith('-')) continue;
            string option = token.StartsWith("--", StringComparison.Ordinal) ? token[2..] : token[1..];
            int equals = option.IndexOf('=');
            string name = equals < 0 ? option : option[..equals];
            if (name.Equals("no-mods", StringComparison.OrdinalIgnoreCase))
                throw new PatchFallbackUnavailableException("Runtime patching requires MelonLoader. Remove --no-mods.");
            if (foundBase || !name.Equals("melonloader.basedir", StringComparison.OrdinalIgnoreCase)) continue;
            foundBase = true;
            string? value = equals >= 0 ? option[(equals + 1)..] :
                i + 1 < args.Count && !args[i + 1].StartsWith('-') ? args[i + 1] : null;
            if (string.IsNullOrWhiteSpace(value)) continue;
            string directory = Path.GetFullPath(value, Path.GetFullPath(gameDirectory));
            if (Directory.Exists(directory) && !File.Exists(FileOps.SafePath(directory, RuntimeInstallation.CompatibilityLayer)))
                throw new PatchFallbackUnavailableException($"The SCP:SL compatibility layer is missing from {directory}. Remove --melonloader.basedir or install it there.");
        }
    }
}

public sealed class PatchFallbackUnavailableException(string reason, Exception? inner = null)
    : IOException($"Runtime patching is unavailable. {reason}\n\n" +
        "Reinstall the full SCPSL-ModLaunch package and use standalone MelonLoader. " +
        "Set loaderMode to Standalone in .modlaunch/settings.json or launch with --new-melonloader=true.", inner);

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
