using System.Security.Cryptography;
using System.Text.Json;

namespace SCPSL.ModLaunch.Core;

/// <summary>Owns the retained originals and the in-place installation state. The caller holds DirectoryLock.</summary>
public sealed class GameFileBackup(string root)
{
    internal static readonly string[] PatchPaths =
        ["GameAssembly.dll", GameFileContract.BundleVersionPath, SessionTransaction.RuntimeMetadataPath, "SCPSL.exe"];
    private static readonly string[] InstallPaths = ["SL-AC.dll", "version.dll", GameFileContract.BootConfigPath];
    private static readonly string[] AllPaths = [.. PatchPaths, .. InstallPaths];
    private string StatePath => FileOps.SafePath(root, ".modlaunch/backup-state.json");
    private string Original(string relative) => FileOps.SafePath(root, ".modlaunch/backup/" + relative);
    private string Live(string relative) => FileOps.SafePath(root, relative);

    public bool IsAvailable() => File.Exists(StatePath) && ReadState().Complete;

    internal void ValidateRecordedOriginals()
    {
        var state = LoadComplete();
        foreach (var file in state.Refresh ?? []) CheckBackupReplacement(state, file.Key, file.Value);
        foreach (var file in state.Hashes.Where(file => state.Refresh?.ContainsKey(file.Key) != true))
            RequireHash(Original(file.Key), file.Value);
    }

    public void Create()
    {
        EnsureIdle();
        if (!File.Exists(StatePath))
        {
            var hashes = PatchPaths.ToDictionary(path => path, path => (string?)FileOps.Hash(Live(path)));
            foreach (string path in PatchPaths)
                if (File.Exists(Original(path)) || Directory.Exists(Original(path)))
                    throw new IOException($"Unrecorded backup already occupies {Original(path)}.");
            Save(new State(1, false, hashes));
        }
        var state = ReadState();
        if (state.Complete)
        {
            ValidateRecordedOriginals();
            return;
        }

        foreach (string path in PatchPaths)
        {
            string original = Original(path);
            if (File.Exists(original)) RequireHash(original, state.Hashes[path]);
            else FileOps.CopyVerified(Live(path), original, state.Hashes[path]!);
        }
        Save(state with { Complete = true });
    }

    public async Task<PatchIdentity> PatchAsync(bool createBackup, string tools, Func<string, Task> patch)
    {
        EnsureIdle();
        if (createBackup && !IsAvailable()) Create();
        var state = LoadComplete();
        state = FinishRefresh(state);
        state = FinishWrites(state, null);
        state = RecoverPatch(state);
        var observed = RefreshOriginals(ref state, state.Hashes.Keys);

        string unity = FileOps.Hash(Live("UnityPlayer.dll"));
        var live = PatchPaths.ToDictionary(path => path, path => observed[path]);
        if (state.Patch is { } current && current.Tools == tools && current.UnityHash == unity &&
            live.All(file => state.Modded.TryGetValue(file.Key, out string? hash) && FileOps.HashEquals(file.Value, hash)))
            return current;

        foreach (var file in live)
            if (file.Value == null) throw new FileNotFoundException($"The required game file is missing: {file.Key}.");
        string attempt = Guid.NewGuid().ToString("N");
        string receipt = Receipt(attempt);
        // ModPatch writes its preflight JSON beside the receipt before any patching.
        Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
        state = BeginWrites(state, "patch-inputs", live, PatchPaths.ToDictionary(path => path, path => state.Hashes[path]));
        state = FinishWrites(state, null);
        state = state with { PendingPatch = new PatchIdentity(tools, unity, "", 0, attempt), Patch = null };
        Save(state);
        await patch(receipt);
        return RecoverPatch(state).Patch ?? throw new InvalidDataException("ModPatch did not produce a verified receipt.");
    }

    public void CompleteInstallation(string bootstrap, string bootstrapHash)
    {
        EnsureIdle();
        var state = FinishRefresh(LoadComplete());
        state = FinishWrites(state, bootstrap);
        state = RecoverPatch(state);
        if (state.Patch == null || PatchPaths.Any(path => !FileOps.HashEquals(ObserveOne(Live(path)), state.Modded[path])))
            throw new IOException("The patched game files changed before installation completed.");

        var current = RefreshOriginals(ref state, InstallPaths, verifyUnchangedBackup: false);
        var expected = new Dictionary<string, string?>
        {
            ["SL-AC.dll"] = null,
            ["version.dll"] = bootstrapHash,
            [GameFileContract.BootConfigPath] = BootReplacement(state) is { } edited
                ? Convert.ToHexString(SHA256.HashData(edited)) : null
        };
        if (current.All(file => FileOps.HashEquals(file.Value, expected[file.Key])) &&
            expected.All(file => state.Modded.TryGetValue(file.Key, out var hash) && FileOps.HashEquals(hash, file.Value))) return;
        FinishWrites(BeginWrites(state, "install", current, expected), bootstrap);
    }

    public bool Restore(Func<IReadOnlyList<string>, bool> confirm)
    {
        EnsureIdle();
        var state = FinishRefresh(LoadComplete());
        // Explicit Restore can abandon an interrupted install or patch after preflight and confirmation.
        if (state.Write is { Kind: "restore" })
        {
            FinishWrites(state, null);
            return true;
        }

        VerifyOriginals(state);
        var live = Observe(state.Hashes.Keys);
        var changes = live.Where(file => !FileOps.HashEquals(file.Value, state.Hashes[file.Key])).ToArray();
        var conflicts = changes.Where(file =>
            (!state.Modded.TryGetValue(file.Key, out string? expected) || !FileOps.HashEquals(file.Value, expected)) &&
            (state.Write == null || !state.Write.After.TryGetValue(file.Key, out string? after) || !FileOps.HashEquals(file.Value, after)))
            .Select(file => file.Key).ToArray();
        foreach (var file in changes) CheckDestination(file.Key);
        if (conflicts.Length != 0 && !confirm(conflicts)) return false;
        EnsureIdle();
        VerifyOriginals(state);
        VerifyObservation(live);
        var before = changes.ToDictionary(file => file.Key, file => file.Value);
        var afterRestore = changes.ToDictionary(file => file.Key, file => state.Hashes[file.Key]);
        FinishWrites(BeginWrites(state with { PendingPatch = null }, "restore", before, afterRestore), null);
        return true;
    }

    // Resume an interrupted root write before inspecting game-file hashes for a Steam update.
    public void RecoverInstallation(Func<string>? bootstrap)
    {
        EnsureIdle();
        if (!File.Exists(StatePath) || !ReadState().Complete) return;
        var state = FinishRefresh(LoadComplete());
        if (state.Write?.Kind == "install" && bootstrap == null)
            throw new IOException("A previous loader installation is unfinished. Use Launch to complete it or Restore to recover the originals.");
        state = FinishWrites(state, state.Write?.Kind == "install" ? bootstrap!() : null);
        RecoverPatch(state);
    }

    private State RecoverPatch(State state)
    {
        if (state.PendingPatch is not { } pending) return state;
        string receipt = Receipt(pending.Attempt);
        var live = Observe(PatchPaths);
        if (!FileOps.HashEquals(FileOps.Hash(Live("UnityPlayer.dll")), pending.UnityHash))
            throw new IOException("UnityPlayer.dll changed during an interrupted Patch. Use Restore before retrying.");
        if (!File.Exists(receipt))
        {
            string[] changed = live.Where(file => !FileOps.HashEquals(file.Value, state.Hashes[file.Key])).Select(file => file.Key).ToArray();
            if (changed.Length != 0 && !ExplainedByEngine(receipt + ".engine.json", state, live, changed))
                throw new IOException("An interrupted Patch left unverified changes in " +
                    string.Join(", ", changed) +
                    ". Use Restore to review the changes and recover the verified originals.");
            var reset = state with { PendingPatch = null };
            if (changed.Length == 0)
            {
                Save(reset);
                return reset;
            }
            return FinishWrites(BeginWrites(reset, "patch-inputs", live,
                PatchPaths.ToDictionary(path => path, path => state.Hashes[path])), null);
        }

        var result = FileOps.ReadJson<PatchResult>(receipt);
        if (!Version.TryParse(result.GameVersion, out _) || string.IsNullOrWhiteSpace(result.UnityVersion) ||
            result.MetadataVersion <= 0 || result.Patches.Count == 0 || result.Patches.Any(item => item.Status == "failed") ||
            result.Files.Count != PatchPaths.Length ||
            !result.Files.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal).SetEquals(PatchPaths) ||
            result.Files.Any(file => file.SourcePath != null || !IsHash(file.Sha256) || !FileOps.HashEquals(live[file.RelativePath], file.Sha256)))
            throw new InvalidDataException("The interrupted Patch receipt does not match the live game files. Use Restore before retrying.");

        foreach (var file in result.Files) state.Modded[file.RelativePath] = file.Sha256;
        state = state with { PendingPatch = null, Patch = pending with
            { UnityVersion = result.UnityVersion, MetadataVersion = result.MetadataVersion } };
        Save(state);
        File.Delete(receipt);
        return state;
    }

    private bool ExplainedByEngine(string receipt, State state, Dictionary<string, string?> live, string[] changed)
    {
        if (!File.Exists(receipt)) return false;
        using var report = JsonDocument.Parse(File.ReadAllBytes(receipt));
        var result = report.RootElement;
        if (result.GetProperty("schemaVersion").GetInt32() != 1 ||
            result.GetProperty("command").GetString() != "patch" ||
            result.GetProperty("stage").GetString() is not ("save" or "complete") ||
            !result.GetProperty("patches").EnumerateArray().Any(item => item.GetProperty("status").GetString() == "applied"))
            return false;
        var confirmed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in result.GetProperty("modifiedFiles").EnumerateArray())
        {
            string? path = entry.GetProperty("path").GetString();
            if (path == null || !Path.IsPathFullyQualified(path)) return false;
            string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (!live.TryGetValue(relative, out string? actual) || !confirmed.Add(relative) ||
                actual == null || !FileOps.HashEquals(actual, entry.GetProperty("afterSha256").GetString()) ||
                !FileOps.HashEquals(state.Hashes[relative], entry.GetProperty("beforeSha256").GetString()))
                return false;
        }
        return confirmed.SetEquals(changed);
    }

    private Dictionary<string, string?> RefreshOriginals(ref State state, IEnumerable<string> paths, bool verifyUnchangedBackup = true)
    {
        var candidates = Observe(paths.ToArray());
        var refresh = new Dictionary<string, string?>();
        foreach (var file in candidates)
        {
            bool recorded = state.Hashes.TryGetValue(file.Key, out string? original);
            if (recorded && (FileOps.HashEquals(original, file.Value) ||
                state.Modded.TryGetValue(file.Key, out var modded) && FileOps.HashEquals(modded, file.Value))) continue;
            if (file.Value == null && PatchPaths.Contains(file.Key))
                throw new FileNotFoundException($"The required game file is missing: {file.Key}.");
            if (!recorded && ObserveOne(Original(file.Key)) != null)
                throw new IOException($"Unrecorded backup already occupies {Original(file.Key)}.");
            refresh.Add(file.Key, file.Value);
        }
        if (refresh.Count != 0 || verifyUnchangedBackup) VerifyOriginals(state);
        if (refresh.Count == 0) return candidates;
        var pending = state with { Refresh = refresh };
        Save(pending);
        state = FinishRefresh(pending);
        return candidates;
    }

    private State FinishRefresh(State state)
    {
        if (state.Refresh == null) return state;
        foreach (var file in state.Refresh) CheckBackupReplacement(state, file.Key, file.Value);
        foreach (var file in state.Hashes.Where(file => !state.Refresh.ContainsKey(file.Key)))
            RequireHash(Original(file.Key), file.Value);
        foreach (var (path, hash) in state.Refresh)
        {
            string original = Original(path);
            RequireHash(Live(path), hash);
            if (!FileOps.HashEquals(ObserveOne(original), hash))
            {
                if (hash == null) File.Delete(original);
                else FileOps.CopyVerified(Live(path), original, hash);
            }
            state.Hashes[path] = hash;
            state.Modded.Remove(path);
        }
        state = state with { Refresh = null, Patch = state.Refresh.Keys.Any(PatchPaths.Contains) ? null : state.Patch };
        Save(state);
        return state;
    }

    private void CheckBackupReplacement(State state, string path, string? hash)
    {
        RequireHash(Live(path), hash);
        string? actual = ObserveOne(Original(path));
        if (!FileOps.HashEquals(actual, hash) && !FileOps.HashEquals(actual, state.Hashes.GetValueOrDefault(path)))
            throw new IOException($"Backup changed during replacement: {path}.");
    }

    private State BeginWrites(State state, string kind, Dictionary<string, string?> before, Dictionary<string, string?> after)
    {
        VerifyObservation(before);
        foreach (string path in before.Keys)
            if (!FileOps.HashEquals(before[path], after[path])) CheckDestination(path);
        state = state with { Write = new PendingWrite(kind, before, after) };
        Save(state);
        return state;
    }

    private State FinishWrites(State state, string? bootstrap)
    {
        if (state.Write is not { } write) return state;
        VerifyOriginals(state);
        var live = Observe(write.After.Keys);
        byte[]? boot = null;
        foreach (var (path, hash) in write.After)
        {
            if (FileOps.HashEquals(live[path], hash)) continue;
            if (!FileOps.HashEquals(live[path], write.Before[path]))
                throw new IOException($"Unexplained change during {write.Kind}: {path}. Use Restore before retrying.");
            CheckDestination(path);
            if (hash == null || write.Kind != "install") continue;
            if (path == "version.dll")
            {
                if (bootstrap == null) throw new IOException("The pending install needs the bundled version.dll to resume.");
                RequireHash(bootstrap, hash);
            }
            else if (path == GameFileContract.BootConfigPath)
            {
                boot = BootReplacement(state);
                if (boot == null || !FileOps.HashEquals(Convert.ToHexString(SHA256.HashData(boot)), hash))
                    throw new InvalidDataException("The recorded boot.config replacement cannot be reconstructed.");
            }
        }

        foreach (var (path, hash) in write.After)
        {
            RequireHash(Live(path), live[path]);
            if (FileOps.HashEquals(live[path], hash)) continue;
            if (hash == null) File.Delete(Live(path));
            else if (write.Kind != "install") FileOps.CopyVerified(Original(path), Live(path), hash);
            else if (path == "version.dll") FileOps.CopyVerified(bootstrap!, Live(path), hash);
            else FileOps.WriteBytes(Live(path), boot!);
            RequireHash(Live(path), hash);
        }

        if (write.Kind == "restore") state = state with { Patch = null, ModdedValues = [] };
        if (write.Kind == "install")
            foreach (var file in write.After) state.Modded[file.Key] = file.Value;
        state = state with { Write = null };
        Save(state);
        return state;
    }

    private byte[]? BootReplacement(State state)
    {
        string relative = GameFileContract.BootConfigPath;
        return state.Hashes[relative] == null ? null : GameFileContract.DisableDirectStorage(File.ReadAllBytes(Original(relative)));
    }

    private State LoadComplete()
    {
        if (!File.Exists(StatePath)) throw new IOException("Run --modlaunch-backup before Patch or Restore.");
        var state = ReadState();
        if (!state.Complete) throw new IOException("The backup is incomplete. Run --modlaunch-backup to finish it.");
        return state;
    }

    private State ReadState()
    {
        var state = FileOps.ReadJson<State>(StatePath);
        if (state.Schema is not (1 or 2) || !ValidMap(state.Hashes, AllPaths) ||
            PatchPaths.Any(path => !state.Hashes.TryGetValue(path, out string? hash) || hash == null) ||
            !ValidMap(state.Modded, state.Hashes.Keys) ||
            state.Refresh is { } refresh && (!ValidMap(refresh, AllPaths) || state.Write != null || state.PendingPatch != null ||
                refresh.Any(file => file.Value == null && PatchPaths.Contains(file.Key))) ||
            state.Patch is { } patch && (!ValidPatch(patch, true) || PatchPaths.Any(path => !state.Modded.ContainsKey(path))) ||
            state.PendingPatch is { } pending && (!ValidPatch(pending, false) || state.Patch != null || state.Write != null) ||
            state.Write is { } write && !ValidWrite(write, state.Hashes))
            throw new InvalidDataException("Invalid game backup inventory or pending operation.");
        return state;
    }

    private static bool ValidWrite(PendingWrite write, Dictionary<string, string?> originals)
    {
        var allowed = write.Kind switch
        {
            "restore" => originals.Keys.AsEnumerable(),
            "patch-inputs" => PatchPaths.AsEnumerable(),
            "install" => InstallPaths.AsEnumerable(),
            _ => Array.Empty<string>()
        };
        return write.Kind is "restore" or "patch-inputs" or "install" &&
            ValidMap(write.Before, allowed) && ValidMap(write.After, allowed) &&
            write.Before.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(write.After.Keys) &&
            (write.Kind == "install"
                ? write.After.Count == InstallPaths.Length && write.After["SL-AC.dll"] == null && IsHash(write.After["version.dll"])
                : write.After.All(file => FileOps.HashEquals(file.Value, originals[file.Key])));
    }

    private static bool ValidPatch(PatchIdentity patch, bool completed) =>
        IsHash(patch.UnityHash) && IsHash(patch.Tools) && Guid.TryParseExact(patch.Attempt, "N", out _) &&
        (!completed || !string.IsNullOrWhiteSpace(patch.UnityVersion) && patch.MetadataVersion > 0);
    private static bool ValidMap(Dictionary<string, string?>? map, IEnumerable<string> allowed) =>
        map != null && map.All(file => allowed.Contains(file.Key, StringComparer.Ordinal) && (file.Value == null || IsHash(file.Value)));
    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private void Save(State state) => FileOps.WriteJson(StatePath, state with { Schema = 2, ModdedValues = state.Modded });
    private string Receipt(string id) => FileOps.SafePath(root, $".modlaunch/patch-reports/{id}.json");
    private Dictionary<string, string?> Observe(IEnumerable<string> paths) => paths.ToDictionary(path => path, path => ObserveOne(Live(path)));
    private void VerifyOriginals(State state)
    {
        foreach (var file in state.Hashes) RequireHash(Original(file.Key), file.Value);
    }
    private void VerifyObservation(Dictionary<string, string?> files)
    {
        foreach (var file in files)
            if (!FileOps.HashEquals(ObserveOne(Live(file.Key)), file.Value))
                throw new IOException($"Game file changed during preflight: {file.Key}.");
    }
    private static string? ObserveOne(string path)
    {
        if (Directory.Exists(path)) throw new IOException($"A directory occupies a managed file path: {path}");
        return File.Exists(path) ? FileOps.Hash(path) : null;
    }
    private static void RequireHash(string path, string? hash)
    {
        if (!FileOps.HashEquals(ObserveOne(path), hash))
            throw new InvalidDataException($"Recorded file failed SHA-256 verification: {path}");
    }

    private void CheckDestination(string relative)
    {
        string path = Live(relative);
        if (File.Exists(path))
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                throw new IOException($"Managed file is read-only: {relative}.");
            return;
        }
        for (string? parent = Path.GetDirectoryName(path); parent != null && !Directory.Exists(parent); parent = Path.GetDirectoryName(parent))
            if (File.Exists(parent)) throw new IOException($"A file occupies a required game directory: {parent}");
    }

    public void EnsureIdle()
    {
        string journal = FileOps.SafePath(root, ".modlaunch/session.json");
        if (File.Exists(journal) || Directory.Exists(journal))
            throw new IOException("A legacy session is active. Restore it with the previous launcher before continuing.");
        string worker = FileOps.SafePath(root, ".modlaunch/patch-worker.lock");
        if (File.Exists(worker))
        {
            try { using var probe = File.Open(worker, FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException ex) { throw new IOException("An earlier ModPatch process is still working in this directory.", ex); }
        }
        GameProcessGuard.EnsureStopped(root);
    }

    public sealed record PatchIdentity(string Tools, string UnityHash, string UnityVersion, int MetadataVersion, string Attempt);
    private sealed record PendingWrite(string Kind, Dictionary<string, string?> Before, Dictionary<string, string?> After);
    private sealed record State(int Schema, bool Complete, Dictionary<string, string?> Hashes,
        Dictionary<string, string?>? ModdedValues = null, PatchIdentity? Patch = null, PatchIdentity? PendingPatch = null,
        Dictionary<string, string?>? Refresh = null, PendingWrite? Write = null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Dictionary<string, string?> Modded => ModdedValues ?? EmptyModded;
        [System.Text.Json.Serialization.JsonIgnore]
        private Dictionary<string, string?> EmptyModded { get; } = new();
    }
}
