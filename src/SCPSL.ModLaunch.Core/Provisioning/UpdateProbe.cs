using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

public enum UpdateState { Checking, Available, Warning, Current }

public sealed record UpdateStatus(UpdateState State, string Details);

// Inspection never enters the installers, extracts a ZIP or fetches an asset (even a checksum).
public static class UpdateProbe
{
    public static Task<UpdateStatus> CheckAsync(string root, LoaderMode mode, Version? launcherVersion, HttpClient http, CancellationToken ct) =>
        CheckAsync(root, mode, launcherVersion, http, new PersistentTools(FileOps.SafePath(root, ".modlaunch"), http, _ => { }), ct);

    internal static async Task<UpdateStatus> CheckAsync(string root, LoaderMode mode, Version? launcherVersion,
        HttpClient http, PersistentTools tools, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool upstream = mode == LoaderMode.Upstream;
        var required = new HashSet<string>();
        var checks = new List<Task<(string? Available, string? Failure)>>();
        var owner = RuntimeInstallation.ReadOwnership(root);
        string? modding = owner.ModdingArchiveSha256 ?? owner.Fingerprint;
        if (File.Exists(FileOps.SafePath(root, PersistentInstallation.PendingRuntimePath)) ||
            File.Exists(FileOps.SafePath(root, PersistentInstallation.LegacyPendingRuntimePath)))
            required.Add("interrupted installation");
        if (!new GameFileBackup(root).HasPlayer(mode)) required.Add("game player");
        var runtime = RuntimeInstallation.CheckPersistentRuntime(root, owner.Fingerprint, modding, mode: mode,
            compatibilityDigest: owner.CompatibilityArchiveSha256);
        if (!runtime.Loader) required.Add("MelonLoader");
        if (upstream && !runtime.Layer) required.Add("SCP:SL compatibility layer");
        if (!upstream && !runtime.Tool) required.Add("FastResources");

        var patch = tools.InspectPatchTools(upstream ? tools.UnityVersion(root) : null);
        if (patch == null) required.Add("ModPatch");
        else
        {
            checks.Add(Check("ModPatch", async () => await tools.CheckEngineAsync(patch, ct, probe: true) != null));
            checks.Add(Check("patch definitions", async () => await tools.CheckDefinitionAsync(patch.DefinitionRevision, ct) != null));
        }
        AddFeed(upstream ? ModdingSource.Official : ModdingSource.Loader, owner.Fingerprint);
        if (upstream) AddFeed(ModdingSource.Loader, owner.CompatibilityArchiveSha256, "SCP:SL compatibility layer");
        else AddFeed(ModdingSource.Snapshot, modding);
        if (launcherVersion != null)
            checks.Add(Check("ModLaunch", async () => await LauncherUpdater.FindUpdateAsync(
                new ArtifactCache(http, _ => { }), launcherVersion, ct) != null));

        var results = await Task.WhenAll(checks);
        ct.ThrowIfCancellationRequested();
        required.UnionWith(results.Select(r => r.Available).OfType<string>());
        var failures = results.Select(r => r.Failure).OfType<string>().ToArray();
        // A failed request cannot erase a known repair or update from another feed.
        var state = required.Count > 0 ? UpdateState.Available : failures.Length > 0 ? UpdateState.Warning : UpdateState.Current;
        var details = new List<string>();
        if (required.Count > 0) details.Add("Install, repair or update " + string.Join(", ", required) + ".");
        if (failures.Length > 0) details.Add("Could not check " + string.Join(", ", failures) + ".");
        return new(state, details.Count == 0 ? "All components are up to date." : string.Join(Environment.NewLine, details));

        void AddFeed(ModdingSource.Feed feed, string? installed, string? component = null)
        {
            component ??= feed.Project;
            var cached = tools.Modding.CachedRelease(feed, ct);
            if (cached == null || !FileOps.HashEquals(installed, cached.ArchiveSha256) || !tools.Modding.IsCached(feed, cached))
                required.Add(component);
            checks.Add(Check(component, async () =>
            {
                var latest = await tools.Modding.LatestAsync(feed, cached, ct, probe: true);
                return cached != null && !feed.IsOlder(latest, cached) && !FileOps.HashEquals(latest.ArchiveSha256, cached.ArchiveSha256);
            }));
        }

        async Task<(string? Available, string? Failure)> Check(string name, Func<Task<bool>> check)
        {
            try { return (await check() ? name : null, null); }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException or JsonException
                    or KeyNotFoundException or InvalidOperationException or OperationCanceledException or FormatException
                    or OverflowException or BadImageFormatException)
            {
                return (null, name);
            }
        }
    }
}
