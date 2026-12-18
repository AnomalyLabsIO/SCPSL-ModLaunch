using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed class FastResources(string root, Action<string> log)
{
    internal const string Executable = "SCPSL.FastResources.exe";
    internal const string Receipt = "SCPSL.FastResources.json";
    private readonly RunTool run = ToolRunner.RunAsync;
    private readonly Func<HostRuntimeInfo> resolveHost = HostRuntime.Resolve;

    internal FastResources(string root, Action<string> log, RunTool run, Func<HostRuntimeInfo> resolveHost) : this(root, log)
    {
        this.run = run;
        this.resolveHost = resolveHost;
    }

    public static bool IsEnabled(string root) => ReadReceiptEnabled(root) == true;

    public static (bool Enabled, bool Checked) GetLaunchSelection(string root, bool preference)
    {
        // A disabled or unreadable receipt may represent an unfinished restore.
        bool? enabled = ReadReceiptEnabled(root);
        return (enabled == true, preference && enabled != false);
    }

    private static bool? ReadReceiptEnabled(string root)
    {
        try
        {
            var file = new FileInfo(FileOps.SafePath(root, Receipt));
            if (!file.Exists) return Directory.Exists(file.FullName) ? false : null;
            if (file.Length > 65536) return false;
            using var receipt = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
            return receipt.RootElement.ValueKind == JsonValueKind.Object &&
                receipt.RootElement.TryGetProperty("Enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public async Task<bool> PrepareLaunchAsync(bool? enable, CancellationToken ct)
    {
        if (enable == false)
        {
            await RestoreAsync(ct);
            return false;
        }
        if (enable == true) await RunAsync("apply", ct);
        try
        {
            if (!File.Exists(FileOps.SafePath(root, Receipt))) return false;
            string output = await RunAsync("refresh", ct);
            using var response = JsonDocument.Parse(output);
            var result = response.RootElement;
            if (result.GetProperty("enabled").GetBoolean() && result.GetProperty("preloadWind").GetBoolean())
                return true;
            log("FastResources wind preload is disabled or unavailable.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or KeyNotFoundException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            log($"FastResources refresh skipped. Continuing without wind preload. {ex.Message}");
        }
        return false;
    }

    public async Task RestoreAsync(CancellationToken ct)
    {
        string receipt = FileOps.SafePath(root, Receipt);
        if (Directory.Exists(receipt)) throw new IOException($"A directory occupies {Receipt}.");
        if (!File.Exists(receipt)) return;
        await RunAsync("restore", ct);
        if (File.Exists(receipt) || Directory.Exists(receipt))
            throw new IOException("FastResources left an undo receipt. Resolve asset conflicts before removing the tool.");
    }

    // Restore originals leaves the dormant loader and its caches available for later use.
    // Retire only our unchanged tool, and only once the audio undo data is gone.
    public async Task UninstallAsync(CancellationToken ct)
    {
        await RestoreAsync(ct);
        new GameFileBackup(root).EnsureIdle();
        string path = FileOps.SafePath(root, Executable);
        if (!File.Exists(path)) return;
        var owner = RuntimeInstallation.ReadOwnership(root);
        var tool = owner.Files.SingleOrDefault(file => file.RelativePath == Executable);
        if (tool == null || !owner.OwnedPaths.Contains(Executable) || !ArtifactCache.Matches(path, tool.Sha256))
        {
            log("Keeping a changed or unowned FastResources tool.");
            return;
        }
        string receipt = FileOps.SafePath(root, Receipt);
        if (File.Exists(receipt) || Directory.Exists(receipt))
            throw new IOException("FastResources undo data reappeared. Keeping the tool.");
        File.Delete(path);
        owner.OwnedPaths.Remove(Executable);
        owner.InstalledPaths?.Remove(Executable);
        owner.Files.Remove(tool);
        owner.Fingerprint = "";
        FileOps.WriteJson(FileOps.SafePath(root, ".modlaunch/runtime-owner.json"), owner);
    }

    private async Task<string> RunAsync(string action, CancellationToken ct)
    {
        new GameFileBackup(root).EnsureIdle();
        string path = FileOps.SafePath(root, Executable);
        var owner = RuntimeInstallation.ReadOwnership(root);
        var tool = owner.Files.SingleOrDefault(file => file.RelativePath == Executable);
        using var input = File.OpenRead(path);
        if (tool == null || !owner.OwnedPaths.Contains(Executable) || !FileOps.HashEquals(FileOps.Hash(input), tool.Sha256))
            throw new InvalidDataException("FastResources is unverified. Use Launch to repair the installation.");
        return await run(path, [action, root], root, resolveHost().DotnetRoot, log, TimeSpan.FromMinutes(5), ct);
    }
}
