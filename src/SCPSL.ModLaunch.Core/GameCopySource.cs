using SCPSL.ModLaunch.Core.Provisioning;

namespace SCPSL.ModLaunch.Core;

public static class GameCopySource
{
    public static void Remember(string destination, string gameExecutable)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(gameExecutable))!;
        var settings = ModLaunchSettings.Load(destination);
        if (string.Equals(directory, settings.CopySource, StringComparison.OrdinalIgnoreCase)) return;
        settings.CopySource = directory;
        settings.Save(destination);
    }

    public static string? Find(string destination) => Find(destination, null);

    internal static string? Find(string destination, Func<string, bool>? accept)
    {
        string? saved = null;
        try { saved = ModLaunchSettings.Load(destination).CopySource; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { }
        if (Usable(saved, destination, accept)) return saved;
        if (!OperatingSystem.IsWindows()) return null;

        string? registered = ReadRegistry(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 700330", "InstallLocation");
        if (Usable(registered, destination, accept)) return registered;
        return FindSteamInstall(destination,
        [
            ReadRegistry(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"),
            ReadRegistry(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
        ], accept);
    }

    private static string? ReadRegistry(string key, string value)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return Microsoft.Win32.Registry.GetValue(key, value, null) as string; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    internal static string? FindSteamInstall(string destination, IEnumerable<string?> roots, Func<string, bool>? accept = null)
    {
        foreach (string? root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) continue;
            if (FromLibrary(root) is { } primary) return primary;
            try
            {
                var libraries = new FileInfo(Path.Combine(root, "steamapps", "libraryfolders.vdf"));
                if (!libraries.Exists || libraries.Length > 1024 * 1024) continue;
                foreach (string line in File.ReadLines(libraries.FullName))
                {
                    if (line.Split('"') is [_, "path", _, var path, ..] &&
                        FromLibrary(path.Replace(@"\\", @"\")) is { } install) return install;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return null;

        string? FromLibrary(string library)
        {
            string folder = Path.Combine(library, "steamapps", "common", "SCP Secret Laboratory");
            return Usable(folder, destination, accept) ? folder : null;
        }
    }

    private static bool Usable(string? folder, string destination, Func<string, bool>? accept) =>
        !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) &&
        File.Exists(Path.Combine(folder, ModdingPackage.Player)) && !Overlaps(folder, destination) &&
        (accept == null || accept(folder));

    internal static bool Overlaps(string source, string destination)
    {
        string from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        string to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        return IsWithin(from, to) || IsWithin(to, from);

        static bool IsWithin(string path, string directory) => path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }
}
