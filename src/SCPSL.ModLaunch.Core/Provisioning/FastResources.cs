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

    // Restore disables automatic refresh before writing assets. Only a successful
    // restore removes the receipt, so a disabled receipt can still need attention.
    public static bool HasReceipt(string root) => File.Exists(FileOps.SafePath(root, Receipt));
    public static bool IsEnabled(string root) => ReadReceiptEnabled(root) == true;

    public static bool? GetLaunchChange(string root, bool preference, bool? requested = null)
    {
        // Explicit CLI commands can apply again or retry a failed restore.
        if (requested.HasValue) return requested;
        // A disabled or unreadable receipt may represent an unfinished restore.
        return ReadReceiptEnabled(root) switch
        {
            null when preference => true,
            true when !preference => false,
            _ => null
        };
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
            if (!HasReceipt(root)) return false;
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

    public Task RestoreAsync(CancellationToken ct) => RestoreAsync(ct, null);

    private async Task RestoreAsync(CancellationToken ct, ModdingSource? bundle, UpdatePolicy policy = UpdatePolicy.Offline)
    {
        string receipt = FileOps.SafePath(root, Receipt);
        if (Directory.Exists(receipt)) throw new IOException($"A directory occupies {Receipt}.");
        if (!File.Exists(receipt)) return;
        await RunAsync("restore", ct, bundle, policy);
        if (File.Exists(receipt) || Directory.Exists(receipt))
            throw new IOException("FastResources left an undo receipt. Resolve asset conflicts before removing the tool.");
    }

    // Restore originals leaves the dormant loader and its caches available for later use.
    // Retire only our unchanged tool, and only once the audio undo data is gone.
    public async Task UninstallAsync(CancellationToken ct, PersistentTools? tools = null, UpdatePolicy policy = UpdatePolicy.Repair)
    {
        await RestoreAsync(ct, tools?.Modding, policy);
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
        owner.ModdingArchiveSha256 = "";
        FileOps.WriteJson(FileOps.SafePath(root, ".modlaunch/runtime-owner.json"), owner);
    }

    private async Task<string> RunAsync(string action, CancellationToken ct, ModdingSource? bundle = null,
        UpdatePolicy policy = UpdatePolicy.Offline)
    {
        new GameFileBackup(root).EnsureIdle();
        string path = FileOps.SafePath(root, Executable);
        var owner = RuntimeInstallation.ReadOwnership(root);
        var tool = owner.Files.SingleOrDefault(file => file.RelativePath == Executable);
        if (tool != null && owner.OwnedPaths.Contains(Executable) && File.Exists(path))
        {
            using var input = File.OpenRead(path);
            if (FileOps.HashEquals(FileOps.Hash(input), tool.Sha256)) return await Run(path);
        }
        if (action != "restore" || bundle == null)
            throw new InvalidDataException("FastResources is unverified. Use Copy game files... with a clean installation.");

        // An older standalone install may have no ownership record. Prefer the
        // verified cache, then fetch only Minimal if this installation allows it.
        var package = await bundle.ResolveAsync(ModdingSource.Snapshot, null,
            policy == UpdatePolicy.Offline ? policy : UpdatePolicy.Repair, ct);
        string stage = FileOps.SafePath(root, $".modlaunch/temporary/restore-{Guid.NewGuid():N}");
        string temporary = FileOps.SafePath(stage, Executable);
        try
        {
            var staged = package.StageFastResources(stage);
            using var input = File.OpenRead(temporary);
            if (!FileOps.HashEquals(FileOps.Hash(input), staged.Sha256))
                throw new InvalidDataException("The cached FastResources tool changed during staging.");
            return await Run(temporary);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            if (Directory.Exists(stage)) Directory.Delete(stage);
        }

        Task<string> Run(string executable) =>
            run(executable, [action, root], root, resolveHost().DotnetRoot, log, TimeSpan.FromMinutes(5), ct);
    }
}
