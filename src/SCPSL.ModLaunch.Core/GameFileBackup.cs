using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SCPSL.ModLaunch.Core.Provisioning;

namespace SCPSL.ModLaunch.Core;

/// <summary>Owns the retained originals and the in-place installation state. The caller holds DirectoryLock.</summary>
public sealed class GameFileBackup(string root)
{
    private const string GameAssembly = "GameAssembly.dll";
    internal static readonly string[] PatchPaths =
        [GameAssembly, GameFileContract.BundleVersionPath, SessionTransaction.RuntimeMetadataPath, "SCPSL.exe"];
    internal const string ProxyPath = "winhttp.dll";
    internal const string LegacyProxyPath = "version.dll";
    private static readonly string[] InstallGamePaths = ["SL-AC.dll", GameFileContract.BootConfigPath];
    private static readonly string[] InstallPaths = [.. InstallGamePaths, ProxyPath];
    private static readonly string[] LegacyInstallPaths = [.. InstallGamePaths, LegacyProxyPath];
    private static readonly string[] MigrationInstallPaths = [.. InstallPaths, LegacyProxyPath];
    private static readonly string[] AllPaths = [.. PatchPaths, .. InstallPaths, LegacyProxyPath];
    private string StatePath => FileOps.SafePath(root, ".modlaunch/backup-state.json");
    private string Original(string relative) => FileOps.SafePath(root, ".modlaunch/backup/" + relative);
    private string Candidate(string relative) => FileOps.SafePath(root, ".modlaunch/patch-candidates/" + relative);
    private string Previous(string attempt, string relative) => FileOps.SafePath(root, $".modlaunch/backup-history/{attempt}/{relative}");
    private string ProxyHistory(string relative, string hash) =>
        FileOps.SafePath(root, $".modlaunch/proxy-history/{hash.ToUpperInvariant()}/{relative}.bak");
    private string Live(string relative) => FileOps.SafePath(root, relative);

    public bool IsAvailable() => File.Exists(StatePath) && ReadState().Complete;

    internal bool HasPlayer(LoaderMode mode)
    {
        if (!File.Exists(StatePath)) return false;
        var state = ReadState();
        if (!state.Complete || state.Patch?.PlayerSha256 == null || state.Patch.Mode != mode || state.Patch.LegacyStandalone ||
            state.PendingPatch != null || state.Write != null || state.Refresh != null ||
            PatchPaths.Any(relative => !File.Exists(Live(relative))) ||
            !FileOps.HashEquals(ObserveOne(Live(ModdingPackage.Player)), state.Patch.PlayerSha256) ||
            !FileOps.HashEquals(ObserveOne(Live(GameFileContract.BundleVersionPath)), state.Modded[GameFileContract.BundleVersionPath]) ||
            File.Exists(Live(LegacyProxyPath)) || File.Exists(Live(RuntimeInstallation.BootstrapPluginPath))) return false;
        if (mode == LoaderMode.Standalone) return !File.Exists(Live(ProxyPath));
        return state.Modded.GetValueOrDefault(ProxyPath) is { } proxy && FileOps.HashEquals(ObserveOne(Live(ProxyPath)), proxy) &&
            !File.Exists(Live(RuntimeInstallation.Bootstrap)) &&
            !File.Exists(Live(FastResources.Receipt));
    }

    internal (bool HasBackup, string PatchState, string? GameVersion) InspectPatch()
    {
        if (!File.Exists(StatePath))
        {
            var standalone = StandalonePatch();
            return standalone == null ? (false, "No recorded patch", null) : (false, StandaloneStatus(standalone), standalone.GameVersion);
        }
        var state = ReadState();
        if (!state.Complete) return (false, "Backup incomplete", null);
        if (state.PendingPatch != null || state.Write != null || state.Refresh != null)
            return (true, "Recovery required", null);

        var live = Observe(state.Hashes.Keys);
        if (state.Patch is { } patch &&
            PatchPaths.All(path => live[path] != null && FileOps.HashEquals(live[path], state.Modded[path])) &&
            FileOps.HashEquals(ObserveOne(Live("UnityPlayer.dll")), patch.UnityHash))
            return (true, "Patched", patch.GameVersion);

        if (state.Patch == null && !FileOps.HashEquals(live[GameAssembly], state.Hashes[GameAssembly]) &&
            StandalonePatch() is { } record && FileOps.HashEquals(record.BaseDllSha256, state.Hashes[GameAssembly]))
            return (true, StandaloneStatus(record), record.GameVersion);

        if (state.Patch == null && state.Modded.TryGetValue(ModdingPackage.Player, out var player) &&
            FileOps.HashEquals(live[ModdingPackage.Player], player))
            return (true, state.Modded.ContainsKey(GameFileContract.BootConfigPath)
                ? "Runtime fallback" : "Unpatched", null);

        return live.All(file => FileOps.HashEquals(file.Value, state.Hashes[file.Key]))
            ? (true, "Original files", null)
            : (true, "Game files changed", null);
    }

    internal void ValidateRecordedOriginals()
    {
        var state = LoadComplete();
        if (state.PendingPatch is { VerifiedReceiptSha256: not null } promoting)
        {
            VerifyPromotionInputs(state, promoting);
            return;
        }
        RecoverMissingAssembly(state);
        foreach (var file in state.Refresh ?? []) CheckBackupReplacement(state, file.Key, file.Value);
        foreach (var file in state.Hashes.Where(file => state.Refresh?.ContainsKey(file.Key) != true))
            RequireHash(Original(file.Key), file.Value);
    }

    private static string StandaloneStatus(GameAssemblyPatchRecord record) => record.HasConfiguredPatches
        ? "Patched" : record.VersionWrites.Count == 0 ? "Reverted edit" : "Version edited";

    private GameAssemblyPatchRecord? StandalonePatch()
    {
        string path = Live(GameAssembly);
        if (!File.Exists(path)) return null;
        try { return GameAssemblyPatchRecord.Read(path); }
        catch (InvalidDataException ex) when (ex.InnerException is BadImageFormatException) { return null; }
    }

    private void RecoverMissingAssembly(State state)
    {
        string original = Original(GameAssembly);
        if (File.Exists(original) || Directory.Exists(original) || state.Refresh != null ||
            state.PendingPatch != null || state.Write != null) return;
        string expected = state.Hashes[GameAssembly]!;
        if (ArtifactCache.Matches(Live(GameAssembly), expected))
            FileOps.CopyVerified(Live(GameAssembly), original, expected);
        else if (StandalonePatch() is { } record && FileOps.HashEquals(record.BaseDllSha256, expected))
            FileOps.WriteBytes(original, GameAssemblyRecovery.Recover(root, Live(GameAssembly), record));
    }

    private sealed record PortableFile(string Path, string? BeforeSha256, string AfterSha256);
    private sealed record PortableState(int SchemaVersion, string Phase, PortableFile[] Files);

    // Standalone ModPatch retains only modified files. Import the originals into our own
    // journal after verifying both sides, including on a retry of an interrupted import.
    private Dictionary<string, string> PortableOriginals(GameAssemblyPatchRecord? record, State? previous,
        Dictionary<string, string?> hashes, Dictionary<string, string?> modded)
    {
        var sources = new Dictionary<string, string>();
        string path = Live(".modpatch/state.json");
        if (!File.Exists(path)) return sources;
        var state = FileOps.ReadJson<PortableState>(path);
        if (state.SchemaVersion != 1 || state.Phase != "applied" || state.Files is not { Length: >= 1 and <= 4 } ||
            record == null || !state.Files.Any(e => e?.Path == GameAssembly))
            throw new InvalidDataException("Finish recovery in ModPatch before importing this installation.");
        foreach (var file in state.Files)
        {
            if (file == null || !PatchPaths.Contains(file.Path) || !IsHash(file.BeforeSha256) || !IsHash(file.AfterSha256) ||
                file.Path == GameAssembly && !FileOps.HashEquals(record.BaseDllSha256, file.BeforeSha256) ||
                previous != null && (!FileOps.HashEquals(hashes[file.Path], file.BeforeSha256) ||
                    !FileOps.HashEquals(modded.GetValueOrDefault(file.Path), file.AfterSha256)))
                throw new InvalidDataException("Invalid ModPatch recovery entry. Restore with ModPatch first.");
            string source = Live(".modpatch/originals/" + file.BeforeSha256);
            if (!sources.TryAdd(file.Path, source)) throw new InvalidDataException("Duplicate ModPatch recovery entry.");
            RequireHash(source, file.BeforeSha256);
            RequireHash(Live(file.Path), file.AfterSha256);
            hashes[file.Path] = file.BeforeSha256;
            modded[file.Path] = file.AfterSha256;
        }
        return sources;
    }

    public void Create() => Create(readRecord: true);

    private void Create(bool readRecord)
    {
        EnsureIdle();
        var state = File.Exists(StatePath) ? ReadState() : null;
        if (state is { Complete: true })
        {
            ValidateRecordedOriginals();
            return;
        }
        var hashes = state?.Hashes ?? PatchPaths.ToDictionary(path => path, path => (string?)FileOps.Hash(Live(path)));
        var modded = state?.Modded ?? new Dictionary<string, string?>();
        byte[]? recovered = null;
        var record = readRecord ? GameAssemblyPatchRecord.Read(Live(GameAssembly)) : null;
        var portable = readRecord ? PortableOriginals(record, state, hashes, modded) : new Dictionary<string, string>();
        if (record != null && portable.Count == 0)
        {
            if (state != null && !FileOps.HashEquals(hashes[GameAssembly], record.BaseDllSha256))
                throw new InvalidDataException("The ModPatch record does not match the interrupted backup.");
            if (state == null) modded[GameAssembly] = hashes[GameAssembly];
            hashes[GameAssembly] = record.BaseDllSha256;
            if (!File.Exists(Original(GameAssembly)))
                recovered = GameAssemblyRecovery.Recover(root, Live(GameAssembly), record);
        }
        RequireHash(Live(GameAssembly), modded.GetValueOrDefault(GameAssembly) ?? hashes[GameAssembly]);

        if (state == null)
        {
            foreach (string path in PatchPaths)
                if (File.Exists(Original(path)) || Directory.Exists(Original(path)))
                    throw new IOException($"Unrecorded backup already occupies {Original(path)}.");
            state = new State(1, false, hashes, modded);
            Save(state);
        }

        foreach (string path in PatchPaths)
        {
            string original = Original(path);
            if (File.Exists(original)) RequireHash(original, state.Hashes[path]);
            else if (path == GameAssembly && recovered != null)
            {
                FileOps.WriteBytes(original, recovered);
                RequireHash(original, state.Hashes[path]);
            }
            else FileOps.CopyVerified(portable.GetValueOrDefault(path) ?? Live(path), original, state.Hashes[path]!);
        }
        Save(state with { Complete = true });
    }

    internal Task<PatchIdentity> PatchAsync(bool createBackup, string tools, Func<string, Task> patch) =>
        PatchAsync(createBackup, tools, null, null, null, (receipt, _) => patch(receipt));

    internal Task<PatchIdentity> PatchAsync(bool createBackup, PatchTools tools, Func<string, string, Task> patch) =>
        PatchAsync(createBackup, tools.Fingerprint, tools.ModPatchVersion, tools.PatchInfoSha256, tools.PlayerSha256, patch, tools.Mode);

    private async Task<PatchIdentity> PatchAsync(bool createBackup, string tools, string? modPatchVersion, string? patchInfoSha256,
        string? playerSha256, Func<string, string, Task> patch, LoaderMode mode = LoaderMode.Standalone) =>
        (await PreparePatchAsync(createBackup, tools, modPatchVersion, patchInfoSha256, playerSha256, patch, mode)).Patch
            ?? throw new InvalidDataException("ModPatch did not produce a verified receipt.");

    // A fallback is valid only for this launch. Never record a successful patch or
    // promote an unverified game update into the retained backup.
    public sealed class RuntimeFallback
    {
        internal RuntimeFallback(Dictionary<string, string?> files) => Files = files;
        internal Dictionary<string, string?> Files { get; }
    }

    internal async Task<RuntimeFallback?> PrepareLaunchAsync(PatchTools? tools, string player, string playerHash,
        LoaderMode mode, Func<string, string, Task> patch, Action<string> log, CancellationToken ct, bool forcePatch = false) =>
        (await PreparePatchAsync(true, tools?.Fingerprint, tools?.ModPatchVersion, tools?.PatchInfoSha256,
            playerHash, patch, mode, player, log, ct, forcePatch)).Fallback;

    private async Task<(PatchIdentity? Patch, RuntimeFallback? Fallback)> PreparePatchAsync(
        bool createBackup, string? tools, string? modPatchVersion,
        string? patchInfoSha256, string? playerSha256, Func<string, string, Task> patch, LoaderMode mode,
        string? stagedPlayer = null, Action<string>? log = null, CancellationToken ct = default, bool forcePatch = false)
    {
        EnsureIdle();
        bool checkRecord = tools == null || modPatchVersion != null;
        if (createBackup && !IsAvailable()) Create(readRecord: checkRecord);
        var state = LoadComplete();
        state = FinishRefresh(state);
        state = FinishWrites(state);
        state = RecoverPatch(state);
        RecoverMissingAssembly(state);
        VerifyOriginals(state);
        var live = Observe(PatchPaths);
        foreach (var file in live)
            if (file.Value == null && (file.Key != ModdingPackage.Player || state.Modded.GetValueOrDefault(file.Key) == null))
                throw new FileNotFoundException($"The required game file is missing: {file.Key}.");
        string unity = FileOps.Hash(Live("UnityPlayer.dll"));
        if (state.FallbackInputs is { } displaced)
        {
            ct.ThrowIfCancellationRequested();
            RecoverFallbackPlayer(state, displaced, live, unity);
            // The original is live again or a different update has superseded it.
            // Clear the pointer with the next journal write. Keep the archive.
            state = state with { FallbackInputs = null };
        }
        if (live[ModdingPackage.Player] == null)
        {
            // A removed, previously installed player can be rebuilt from the retained original.
            state = FinishWrites(BeginWrites(state, "patch-inputs",
                new() { [ModdingPackage.Player] = null }, new() { [ModdingPackage.Player] = state.Hashes[ModdingPackage.Player] }));
            live[ModdingPackage.Player] = state.Hashes[ModdingPackage.Player];
        }
        var record = checkRecord ? GameAssemblyPatchRecord.Read(Live(GameAssembly)) : null;
        RequireHash(Live(GameAssembly), live[GameAssembly]);
        if (record != null && !FileOps.HashEquals(record.BaseDllSha256, state.Hashes[GameAssembly]))
        {
            // A standalone patch on a newer game needs its own base. Feed it through
            // normal candidate promotion so the old backup survives a failed repatch.
            var original = GameAssemblyRecovery.Recover(root, Live(GameAssembly), record);
            EnsureIdle();
            VerifyObservation(live);
            CheckDestination(GameAssembly);
            FileOps.WriteBytes(Live(GameAssembly), original);
            RequireHash(Live(GameAssembly), record.BaseDllSha256);
            live[GameAssembly] = record.BaseDllSha256;
            record = null;
        }

        if (!forcePatch && state.Patch is { LegacyStandalone: false } current && current.Mode == mode &&
            (tools == null || current.Tools == tools) && current.UnityHash == unity &&
            FileOps.HashEquals(current.PlayerSha256, playerSha256) &&
            (playerSha256 == null || FileOps.HashEquals(live[ModdingPackage.Player], playerSha256) &&
                (mode == LoaderMode.Upstream || FileOps.HashEquals(live[SessionTransaction.RuntimeMetadataPath], state.Hashes[SessionTransaction.RuntimeMetadataPath]))) &&
            live.All(file => state.Modded.TryGetValue(file.Key, out string? hash) && FileOps.HashEquals(file.Value, hash)) &&
            (!checkRecord || record is { HasConfiguredPatches: true } &&
                record.ModPatchVersion == (modPatchVersion ?? current.ModPatchVersion) &&
                FileOps.HashEquals(record.PatchInfoSha256, patchInfoSha256 ?? current.PatchInfoSha256)))
            return (current, null);

        Dictionary<string, string?> candidates = record == null
            ? live.Where(file => !FileOps.HashEquals(file.Value, state.Hashes[file.Key]) &&
                !FileOps.HashEquals(file.Value, state.Modded.GetValueOrDefault(file.Key))).ToDictionary(file => file.Key, file => file.Value)
            : [];
        var pending = tools == null ? null : new PatchIdentity(tools, unity, "", 0, Guid.NewGuid().ToString("N"))
        {
            Mode = mode,
            CorrectBundleVersion = playerSha256 != null,
            ModPatchVersion = modPatchVersion, PatchInfoSha256 = patchInfoSha256, PlayerSha256 = playerSha256,
            Candidates = candidates.Count == 0 ? null : candidates
        };
        if (pending != null)
            foreach (var file in candidates)
                FileOps.CopyVerified(Live(file.Key), Candidate(file.Key), file.Value!);
        VerifyObservation(live);
        ct.ThrowIfCancellationRequested();
        var before = live.Where(file => !candidates.ContainsKey(file.Key)).ToDictionary(file => file.Key, file => file.Value);
        state = BeginWrites(state, "patch-inputs", before, before.Keys.ToDictionary(path => path, path => state.Hashes[path]));
        state = FinishWrites(state);
        var inputs = PatchInputs(state, candidates);
        inputs.Add("UnityPlayer.dll", unity);
        VerifyObservation(inputs);
        state = state with { PendingPatch = pending, Patch = null };
        Save(state);
        if (pending != null)
        {
            string receipt = Receipt(pending.Attempt);
            Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
            try
            {
                await patch(receipt, PatchInputPath(pending, SessionTransaction.RuntimeMetadataPath));
                if (!File.Exists(receipt)) log?.Invoke("ERROR: ModPatch did not produce a receipt.");
            }
            catch (Exception ex) when (stagedPlayer != null && !ct.IsCancellationRequested &&
                ex is IOException or InvalidDataException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                log?.Invoke($"ERROR: ModPatch failed. {ex}");
            }
            // Validate a finished receipt or roll back only writes proven by the
            // engine report. Unknown writes and invalid receipts remain fatal.
            ct.ThrowIfCancellationRequested();
            EnsureIdle();
            state = RecoverPatch(state);
            if (state.Patch != null || stagedPlayer == null) return (state.Patch, null);
        }
        if (mode != LoaderMode.Standalone)
            throw new PatchFallbackUnavailableException("The upstream player cannot require the offline compatibility layer.");
        return (null, InstallFallbackPlayer(state, inputs, stagedPlayer!, playerSha256!, log!));
    }

    private void RecoverFallbackPlayer(State state, Dictionary<string, string?> displaced,
        Dictionary<string, string?> live, string unity)
    {
        const string exe = ModdingPackage.Player;
        // Return the displaced executable to the normal candidate workflow only
        // for the same update, and never overwrite a newer executable.
        if (live[exe] != null && !FileOps.HashEquals(live[exe], state.Modded[exe]) ||
            !FileOps.HashEquals(displaced["UnityPlayer.dll"], unity) ||
            live.Any(file => file.Key != exe && !FileOps.HashEquals(displaced[file.Key], file.Value))) return;

        string hash = displaced[exe]!;
        CheckDestination(exe);
        RequireHash(Live(exe), live[exe]);
        FileOps.CopyVerified(Previous(hash, exe), Live(exe), hash);
        live[exe] = hash;
    }

    private RuntimeFallback InstallFallbackPlayer(State state, Dictionary<string, string?> inputs, string player,
        string playerHash, Action<string> log)
    {
        VerifyObservation(inputs);
        if (GameAssemblyPatchRecord.Read(Live(GameAssembly)) != null)
            throw new InvalidDataException("Runtime startup requires the restored, unpatched GameAssembly.dll.");

        const string exe = ModdingPackage.Player;
        if (!FileOps.HashEquals(inputs[exe], state.Hashes[exe]) && !FileOps.HashEquals(inputs[exe], playerHash))
        {
            // A game update may supply a different executable. Preserve it
            // separately without promoting any unverified patch candidates.
            string archive = Previous(inputs[exe]!, exe);
            if (File.Exists(archive)) RequireHash(archive, inputs[exe]);
            else FileOps.CopyVerified(Live(exe), archive, inputs[exe]!);
            state = state with { FallbackInputs = new(inputs) };
            log($"Saved the updated game executable in {archive}.");
        }
        // Journal ownership before copying, just as for the upstream proxy.
        state.Modded[exe] = playerHash;
        Save(state);
        RequireHash(Live(exe), inputs[exe]);
        if (!FileOps.HashEquals(inputs[exe], playerHash)) FileOps.CopyVerified(player, Live(exe), playerHash);
        inputs[exe] = playerHash;
        return new RuntimeFallback(inputs);
    }

    public void CompleteInstallation(RuntimeFallback? fallback = null)
    {
        EnsureIdle();
        var state = RecoverPatch(FinishWrites(FinishRefresh(LoadComplete())));
        if (fallback != null) VerifyFallback(state, fallback);
        else if (state.Patch == null || PatchPaths.Any(path => !FileOps.HashEquals(ObserveOne(Live(path)), state.Modded[path])))
            throw new IOException("The patched game files changed before installation completed.");

        var current = RefreshOriginals(ref state, InstallGamePaths, verifyUnchangedBackup: false);
        var expected = new Dictionary<string, string?>
        {
            ["SL-AC.dll"] = null,
            [GameFileContract.BootConfigPath] = BootReplacement(state) is { } edited
                ? Convert.ToHexString(SHA256.HashData(edited)) : null
        };
        if (current.All(file => FileOps.HashEquals(file.Value, expected[file.Key])) &&
            expected.All(file => state.Modded.TryGetValue(file.Key, out var hash) && FileOps.HashEquals(hash, file.Value))) return;
        FinishWrites(BeginWrites(state, "install-game", current, expected));
    }

    // Record ownership before activation so even a power loss between the copy and
    // the final validation leaves Restore with an exact, removable proxy identity.
    internal void InstallProxy(string source, string sha256)
    {
        EnsureIdle();
        var state = LoadComplete();
        if (state.Patch?.Mode != LoaderMode.Upstream || !IsHash(sha256) ||
            ObserveOne(Live(RuntimeInstallation.Bootstrap)) != null || state.Hashes.GetValueOrDefault(ProxyPath) != null)
            throw new IOException("Cannot activate the upstream proxy with the current player or bootstrap.");
        RequireHash(Original(ProxyPath), null);
        if (ObserveOne(Live(ProxyPath)) is { } existing)
        {
            if (FileOps.HashEquals(existing, sha256) && FileOps.HashEquals(state.Modded.GetValueOrDefault(ProxyPath), sha256)) return;
            throw new IOException("winhttp.dll changed during installation.");
        }
        RequireHash(source, sha256);
        state.Hashes[ProxyPath] = null;
        state.Modded[ProxyPath] = sha256;
        Save(state);
        RequireHash(Live(ProxyPath), null);
        FileOps.CopyVerified(source, Live(ProxyPath), sha256);
        RequireHash(Live(ProxyPath), sha256);
    }

    // Old proxies cannot coexist with the player's direct bootstrap. Preserve even an
    // unrecorded winhttp.dll before removing it, and never claim an unrelated version.dll.
    private void RetireProxies(State? state, Action<string>? log, string? keepProxy = null)
    {
        foreach (string relative in new[] { ProxyPath, LegacyProxyPath })
        {
            string? hash = ObserveOne(Live(relative));
            if (hash == null) continue;
            if (relative == ProxyPath && FileOps.HashEquals(hash, keepProxy)) continue;
            if (relative == LegacyProxyPath &&
                (state == null || !state.Hashes.TryGetValue(relative, out var original) || original != null ||
                 !FileOps.HashEquals(hash, state.Modded.GetValueOrDefault(relative)) &&
                 !FileOps.HashEquals(hash, state.Write?.After.GetValueOrDefault(relative)) &&
                 !FileOps.HashEquals(hash, state.Write?.DisplacedProxies?.GetValueOrDefault(relative))))
                continue;
            ArchiveProxy(relative, hash);
            RequireHash(Live(relative), hash);
            File.Delete(Live(relative));
            log?.Invoke($"Removed {relative} from the game directory. Saved a copy in .modlaunch/proxy-history/{hash}.");
        }
    }

    private void ArchiveProxy(string relative, string hash)
    {
        string history = ProxyHistory(relative, hash);
        if (ObserveOne(history) == null) FileOps.CopyVerified(Live(relative), history, hash);
        RequireHash(history, hash);
    }

    // Copy has already replaced the game files. Keep the local player's identity so
    // Launch cannot promote it to an original when it sees the updated game.
    internal void RecordCleanCopy()
    {
        if (!File.Exists(StatePath)) return;
        State state;
        try { state = ReadState(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            // A foreign or damaged journal must not block Copy or be overwritten.
            return;
        }
        if (state.PendingPatch != null || state.Write != null || state.Refresh != null ||
            state.Patch == null && !state.Modded.ContainsKey(ModdingPackage.Player)) return;
        var retained = new Dictionary<string, string?>();
        if (state.Modded.TryGetValue(ModdingPackage.Player, out var player) && player != null &&
            !FileOps.HashEquals(player, state.Hashes[ModdingPackage.Player]) &&
            FileOps.HashEquals(player, ObserveOne(Live(ModdingPackage.Player))))
            retained[ModdingPackage.Player] = player;
        string? proxy = state.Patch?.Mode == LoaderMode.Upstream ? state.Modded.GetValueOrDefault(ProxyPath) : null;
        if (proxy != null && File.Exists(Live(ProxyPath)))
        {
            RequireHash(Live(ProxyPath), proxy);
            ArchiveProxy(ProxyPath, proxy);
            RequireHash(Live(ProxyPath), proxy);
            File.Delete(Live(ProxyPath));
        }
        else proxy = null;
        try { Save(state with { Patch = null, ModdedValues = retained,
            FallbackInputs = retained.ContainsKey(ModdingPackage.Player) ? state.FallbackInputs : null }); }
        catch
        {
            if (proxy != null && !File.Exists(Live(ProxyPath))) FileOps.CopyVerified(ProxyHistory(ProxyPath, proxy), Live(ProxyPath), proxy);
            throw;
        }
    }

    public bool Restore(Func<IReadOnlyList<string>, bool> confirm)
    {
        EnsureIdle();
        if (!File.Exists(StatePath) && StandalonePatch() != null) Create();
        var state = FinishRefresh(LoadComplete());
        // Explicit Restore can abandon an interrupted install or patch after preflight and confirmation.
        if (state.Write is { Kind: "restore" } restoring)
        {
            if (!restoring.ClearPendingMelonLoader)
            {
                state = state with { Write = restoring with { ClearPendingMelonLoader = true } };
                Save(state);
            }
            FinishWrites(state);
            return true;
        }
        if (state.PendingPatch is { VerifiedReceiptSha256: not null }) state = RecoverPatch(state);

        RecoverMissingAssembly(state);
        VerifyOriginals(state);
        VerifyDisplacedProxies(state.Write);
        var live = Observe(state.Hashes.Keys);
        var changes = live.Where(file => !FileOps.HashEquals(file.Value, state.Hashes[file.Key])).ToArray();
        var conflicts = changes.Where(file =>
            (!state.Modded.TryGetValue(file.Key, out string? expected) || !FileOps.HashEquals(file.Value, expected)) &&
            (state.Write == null || !state.Write.After.TryGetValue(file.Key, out string? after) || !FileOps.HashEquals(file.Value, after)) &&
            (state.Write?.DisplacedProxies?.TryGetValue(file.Key, out string? displaced) != true || !FileOps.HashEquals(file.Value, displaced)))
            .Select(file => file.Key).ToArray();
        foreach (var file in changes) CheckDestination(file.Key);
        if (conflicts.Length != 0 && !confirm(conflicts)) return false;
        EnsureIdle();
        VerifyOriginals(state);
        VerifyObservation(live);
        var before = changes.ToDictionary(file => file.Key, file => file.Value);
        var afterRestore = before.Keys.ToDictionary(path => path, path => state.Hashes[path]);
        FinishWrites(BeginWrites(state with { PendingPatch = null }, "restore", before, afterRestore,
            clearPendingMelonLoader: true));
        if (state.PendingPatch is { } abandoned) CleanupAttempt(abandoned);
        return true;
    }

    internal void FinishPendingRestore()
    {
        if (File.Exists(StatePath) && ReadState() is { Complete: true, Write.Kind: "restore" } state)
            FinishWrites(state);
    }

    // Resume old writes before inspecting Steam updates. An interrupted proxy install
    // still has valid game-file work, but its obsolete DLL must never be reinstalled.
    public void RecoverInstallation(Action<string>? log = null, string? targetProxy = null)
    {
        EnsureIdle();
        if (!File.Exists(StatePath) || ReadState() is not { Complete: true } state)
        {
            RetireProxies(null, log);
            return;
        }
        state = FinishRefresh(state);
        if (state.Write is { Kind: "install" } legacy)
        {
            VerifyOriginals(state);
            VerifyDisplacedProxies(legacy);
            RetireProxies(state, log);
            state = state with { Write = new PendingWrite("install-game",
                InstallGamePaths.ToDictionary(path => path, path => legacy.Before[path]),
                InstallGamePaths.ToDictionary(path => path, path => legacy.After[path])) };
            Save(state);
        }
        state = RecoverPatch(FinishWrites(state));
        bool keepProxy = targetProxy != null && state.Patch?.Mode == LoaderMode.Upstream &&
            FileOps.HashEquals(state.Modded.GetValueOrDefault(ProxyPath), targetProxy) &&
            FileOps.HashEquals(ObserveOne(Live(ProxyPath)), targetProxy) && !File.Exists(Live(RuntimeInstallation.Bootstrap));
        RetireProxies(state, log, keepProxy ? targetProxy : null);
        bool changed = false;
        foreach (string path in new[] { ProxyPath, LegacyProxyPath })
        {
            if (path == ProxyPath && keepProxy) continue;
            if (!state.Hashes.TryGetValue(path, out var original) || original != null) continue;
            state.Hashes.Remove(path);
            state.Modded.Remove(path);
            changed = true;
        }
        if (changed) Save(state);
    }

    private State RecoverPatch(State state)
    {
        if (state.PendingPatch is not { } pending) return state;
        string receipt = Receipt(pending.Attempt);
        if (pending.VerifiedReceiptSha256 != null) return PromotePatch(state, pending);

        VerifyOriginals(state);
        var inputs = PatchInputs(state, pending.Candidates);
        foreach (string path in pending.Candidates?.Keys.AsEnumerable() ?? []) RequireHash(Candidate(path), inputs[path]);
        var live = Observe(PatchPaths);
        if (!FileOps.HashEquals(FileOps.Hash(Live("UnityPlayer.dll")), pending.UnityHash))
            throw new IOException("UnityPlayer.dll changed during an interrupted Patch. Use Restore before retrying.");
        if (!File.Exists(receipt))
        {
            string[] changed = live.Where(file => !FileOps.HashEquals(file.Value, inputs[file.Key])).Select(file => file.Key).ToArray();
            if (changed.Length != 0 && !ExplainedByEngine(receipt + ".engine.json", inputs, live, changed))
                throw new IOException("An interrupted Patch left unverified changes in " +
                    string.Join(", ", changed) +
                    ". Use Restore to review the changes and recover the verified originals.");
            foreach (string path in changed) CheckDestination(path);
            // The persisted engine report and input hashes also allow a partially completed rollback to resume.
            foreach (string path in changed)
            {
                RequireHash(Live(path), live[path]);
                FileOps.CopyVerified(PatchInputPath(pending, path), Live(path), inputs[path]!);
            }
            VerifyObservation(inputs);
            var reset = state with { PendingPatch = null };
            Save(reset);
            CleanupAttempt(pending);
            return reset;
        }

        byte[] receiptBytes = File.ReadAllBytes(receipt);
        var result = ReadReceipt(receiptBytes);
        if (result.Files.Any(file => !FileOps.HashEquals(live[file.RelativePath], file.Sha256)))
            throw new InvalidDataException("The interrupted Patch receipt does not match the live game files. Use Restore before retrying.");
        if (pending.PlayerSha256 != null)
        {
            if (!FileOps.HashEquals(live[ModdingPackage.Player], pending.PlayerSha256))
                throw new InvalidDataException("The selected player does not match the patch receipt.");
            const string bundle = GameFileContract.BundleVersionPath;
            bool changed = !FileOps.HashEquals(live[bundle], inputs[bundle]);
            if (pending.LegacyStandalone
                ? changed || result.BundleVersion != null
                : result.BundleVersion == null || !result.BundleVersion.Matches(result.GameVersion, live[bundle]!) ||
                  (result.BundleVersion.Status == "applied") != changed)
                throw new InvalidDataException("The Unity bundle version does not match the patch receipt.");
            const string metadata = SessionTransaction.RuntimeMetadataPath;
            if (pending.Mode == LoaderMode.Upstream)
                GameFileContract.VerifyMetadata(root, PatchInputPath(pending, metadata), inputs[metadata]!, result.MetadataVersion);
            else if (!FileOps.HashEquals(live[metadata], inputs[metadata]))
                throw new InvalidDataException("Standalone ModPatch must preserve the original metadata.");
        }
        if (pending.ModPatchVersion != null)
        {
            var record = GameAssemblyPatchRecord.Read(Live(GameAssembly));
            if (record is not { HasConfiguredPatches: true } || record.ModPatchVersion != pending.ModPatchVersion ||
                !FileOps.HashEquals(record.PatchInfoSha256, pending.PatchInfoSha256) ||
                !FileOps.HashEquals(record.BaseDllSha256, inputs[GameAssembly]) || record.GameVersion != result.GameVersion ||
                record.UnityVersion != result.UnityVersion || record.MetadataVersion != result.MetadataVersion)
                throw new InvalidDataException("The ModPatch record does not match the verified Patch receipt and selected inputs. Use Restore before retrying.");
        }
        VerifyObservation(live);

        if (pending.Candidates == null) return CompletePatch(state, pending, result);

        // Persist the verified receipt before replacing any retained original. Recovery can then
        // finish promotion even if the live files have changed since the patch was verified.
        pending = pending with { VerifiedReceiptSha256 = Convert.ToHexString(SHA256.HashData(receiptBytes)) };
        state = state with { PendingPatch = pending };
        Save(state);
        return PromotePatch(state, pending);
    }

    private static PatchResult ReadReceipt(byte[] bytes)
    {
        var result = JsonSerializer.Deserialize<PatchResult>(bytes, JsonDefaults.Options);
        if (result == null) throw new InvalidDataException("The Patch receipt is empty.");
        if (!Version.TryParse(result.GameVersion, out _) || string.IsNullOrWhiteSpace(result.UnityVersion) ||
            result.MetadataVersion <= 0 || result.Patches is not { Count: > 0 } || result.Patches.Any(item => item == null || item.Status == "failed") ||
            result.Files == null || result.Files.Count != PatchPaths.Length || result.Files.Any(file => file == null) ||
            !result.Files.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal).SetEquals(PatchPaths) ||
            result.Files.Any(file => file.SourcePath != null || !IsHash(file.Sha256)))
            throw new InvalidDataException("The Patch receipt is invalid. Use Restore before retrying.");
        return result;
    }

    private State PromotePatch(State state, PatchIdentity pending)
    {
        byte[] receiptBytes = File.ReadAllBytes(Receipt(pending.Attempt));
        if (!FileOps.HashEquals(Convert.ToHexString(SHA256.HashData(receiptBytes)), pending.VerifiedReceiptSha256))
            throw new InvalidDataException("The verified Patch receipt changed during backup promotion.");
        var result = ReadReceipt(receiptBytes);
        VerifyPromotionInputs(state, pending);
        foreach (string path in pending.Candidates!.Keys)
        {
            string previous = Previous(pending.Attempt, path);
            if (!File.Exists(previous)) FileOps.CopyVerified(Original(path), previous, state.Hashes[path]!);
        }
        foreach (var (path, hash) in pending.Candidates)
        {
            string retained = Original(path);
            string? observed = ObserveOne(retained);
            if (!FileOps.HashEquals(observed, hash))
            {
                if (!FileOps.HashEquals(observed, state.Hashes[path]))
                    throw new InvalidDataException("A retained original changed during backup promotion: " + path);
                FileOps.CopyVerified(Candidate(path), retained, hash!);
            }
            state.Hashes[path] = hash;
        }
        return CompletePatch(state, pending, result);
    }

    private void VerifyPromotionInputs(State state, PatchIdentity pending)
    {
        foreach (var (path, originalHash) in state.Hashes)
        {
            if (!pending.Candidates!.TryGetValue(path, out var candidateHash))
            {
                RequireHash(Original(path), originalHash);
                continue;
            }

            RequireHash(Candidate(path), candidateHash);
            string? retained = ObserveOne(Original(path));
            string? previous = ObserveOne(Previous(pending.Attempt, path));
            if ((previous != null && !FileOps.HashEquals(previous, originalHash)) ||
                (!FileOps.HashEquals(retained, originalHash) &&
                    (!FileOps.HashEquals(retained, candidateHash) || previous == null)))
                throw new InvalidDataException("A retained original changed during backup promotion: " + path);
        }
    }

    private State CompletePatch(State state, PatchIdentity pending, PatchResult result)
    {
        foreach (var file in result.Files) state.Modded[file.RelativePath] = file.Sha256;
        state = state with { PendingPatch = null, Patch = pending with
        {
            UnityVersion = result.UnityVersion, MetadataVersion = result.MetadataVersion, GameVersion = result.GameVersion,
            Candidates = null, VerifiedReceiptSha256 = null
        } };
        Save(state);
        CleanupAttempt(pending);
        return state;
    }

    private void CleanupAttempt(PatchIdentity pending)
    {
        string receipt = Receipt(pending.Attempt);
        foreach (string path in (pending.Candidates?.Keys.Select(Candidate) ?? []).Append(receipt).Append(receipt + ".engine.json"))
            if (File.Exists(path)) File.Delete(path);
    }

    private static Dictionary<string, string?> PatchInputs(State state, Dictionary<string, string?>? candidates) =>
        PatchPaths.ToDictionary(path => path, path => candidates?.GetValueOrDefault(path) ?? state.Hashes[path]);

    private string PatchInputPath(PatchIdentity attempt, string relative) =>
        attempt.Candidates?.ContainsKey(relative) == true ? Candidate(relative) : Original(relative);

    private bool ExplainedByEngine(string receipt, Dictionary<string, string?> inputs, Dictionary<string, string?> live, string[] changed)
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
            if (!live.TryGetValue(relative, out string? actual) || !confirmed.Add(relative) || actual == null ||
                (!FileOps.HashEquals(actual, inputs[relative]) && !FileOps.HashEquals(actual, entry.GetProperty("afterSha256").GetString())) ||
                !FileOps.HashEquals(inputs[relative], entry.GetProperty("beforeSha256").GetString()))
                return false;
        }
        return confirmed.IsSupersetOf(changed);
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

    private State BeginWrites(State state, string kind, Dictionary<string, string?> before, Dictionary<string, string?> after,
        Dictionary<string, string>? displacedProxies = null, bool clearPendingMelonLoader = false)
    {
        VerifyObservation(before);
        foreach (string path in before.Keys)
            if (!FileOps.HashEquals(before[path], after[path])) CheckDestination(path);
        state = state with { Write = new PendingWrite(kind, before, after, displacedProxies, clearPendingMelonLoader) };
        Save(state);
        return state;
    }

    private State FinishWrites(State state)
    {
        if (state.Write is not { } write) return state;
        if (write.Kind == "install")
            throw new IOException("Use Launch to migrate the previous installation or Restore to recover the originals.");
        VerifyOriginals(state);
        VerifyDisplacedProxies(write);
        if (write.ClearPendingMelonLoader)
        {
            if (Directory.Exists(Live(PersistentInstallation.PendingRuntimePath)) || Directory.Exists(Live(PersistentInstallation.LegacyPendingRuntimePath)))
                throw new IOException("A directory occupies the pending MelonLoader installation file.");
            CheckDestination(PersistentInstallation.PendingRuntimePath);
            CheckDestination(PersistentInstallation.LegacyPendingRuntimePath);
        }
        var live = Observe(write.After.Keys);
        byte[]? boot = null;
        foreach (var (path, hash) in write.After)
        {
            if (FileOps.HashEquals(live[path], hash)) continue;
            if (!FileOps.HashEquals(live[path], write.Before[path]))
                throw new IOException($"Unexplained change during {write.Kind}: {path}. Use Restore before retrying.");
            CheckDestination(path);
            if (hash == null || write.Kind != "install-game") continue;
            if (path == GameFileContract.BootConfigPath)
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
            if (hash == null)
            {
                if (path is ProxyPath or LegacyProxyPath) ArchiveProxy(path, live[path]!);
                File.Delete(Live(path));
            }
            else if (write.Kind != "install-game") FileOps.CopyVerified(Original(path), Live(path), hash);
            else FileOps.WriteBytes(Live(path), boot!);
            RequireHash(Live(path), hash);
        }

        if (write.Kind == "restore")
        {
            if (write.ClearPendingMelonLoader)
            {
                File.Delete(Live(PersistentInstallation.PendingRuntimePath));
                File.Delete(Live(PersistentInstallation.LegacyPendingRuntimePath));
            }
            if (state.Hashes.TryGetValue(LegacyProxyPath, out var original) && original == null)
                state.Hashes.Remove(LegacyProxyPath);
            state = state with { Patch = null, ModdedValues = [], FallbackInputs = null };
        }
        if (write.Kind == "install-game")
            foreach (var file in write.After) state.Modded[file.Key] = file.Value;
        state = state with { Write = null };
        Save(state);
        return state;
    }

    private void VerifyDisplacedProxies(PendingWrite? write)
    {
        if (write?.DisplacedProxies is not { } displaced) return;
        foreach (var (path, hash) in displaced) RequireHash(ProxyHistory(path, hash), hash);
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
        if (state.Schema is not (1 or 2 or 3 or 4 or 5) || !ValidMap(state.Hashes, AllPaths) ||
            PatchPaths.Any(path => !state.Hashes.TryGetValue(path, out string? hash) || hash == null) ||
            !ValidMap(state.Modded, state.Hashes.Keys) ||
            (state.Schema == 5) != (state.FallbackInputs != null) ||
            state.FallbackInputs is { } inputs && (!state.Complete || state.Patch != null || state.PendingPatch != null ||
                inputs.Count != PatchPaths.Length + 1 || !ValidMap(inputs, PatchPaths.Append("UnityPlayer.dll")) ||
                inputs.ContainsValue(null) || state.Modded.GetValueOrDefault(ModdingPackage.Player) == null ||
                FileOps.HashEquals(inputs[ModdingPackage.Player], state.Hashes[ModdingPackage.Player]) ||
                FileOps.HashEquals(inputs[ModdingPackage.Player], state.Modded[ModdingPackage.Player])) ||
            state.Refresh is { } refresh && (!ValidMap(refresh, AllPaths) || state.Write != null || state.PendingPatch != null ||
                refresh.Any(file => file.Value == null && PatchPaths.Contains(file.Key))) ||
            state.Patch is { } patch && (!ValidPatch(patch, true) || PatchPaths.Any(path => !state.Modded.ContainsKey(path))) ||
            state.PendingPatch is { } pending && (!ValidPatch(pending, false) || state.Patch != null || state.Write != null ||
                pending.Candidates?.Any(file => FileOps.HashEquals(file.Value, state.Hashes[file.Key])) == true) ||
            state.Write is { } write && !ValidWrite(write, state.Hashes))
            throw new InvalidDataException("Invalid game backup inventory or pending operation.");
        return state;
    }

    private static bool ValidWrite(PendingWrite write, Dictionary<string, string?> originals)
    {
        if (write.Before == null || write.After == null) return false;
        string proxy = write.After.ContainsKey(ProxyPath) ? ProxyPath : LegacyProxyPath;
        var allowed = write.Kind switch
        {
            "restore" => originals.Keys.AsEnumerable(),
            "patch-inputs" => PatchPaths.AsEnumerable(),
            "install-game" => InstallGamePaths.AsEnumerable(),
            "install" when proxy == ProxyPath => MigrationInstallPaths.AsEnumerable(),
            "install" => LegacyInstallPaths.AsEnumerable(),
            _ => Array.Empty<string>()
        };
        return write.Kind is "restore" or "patch-inputs" or "install" or "install-game" &&
            (!write.ClearPendingMelonLoader || write.Kind == "restore") &&
            ValidMap(write.Before, allowed) && ValidMap(write.After, allowed) &&
            write.Before.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(write.After.Keys) &&
            write.After.Keys.All(originals.ContainsKey) &&
            (write.Kind == "install"
                ? ValidInstallWrite(write, originals, proxy)
                : write.DisplacedProxies == null && (write.Kind == "install-game"
                    ? write.After.Count == InstallGamePaths.Length && write.After["SL-AC.dll"] == null &&
                        (write.After[GameFileContract.BootConfigPath] == null) == (originals[GameFileContract.BootConfigPath] == null)
                    : write.After.All(file => FileOps.HashEquals(file.Value, originals[file.Key]))));
    }

    private static bool ValidInstallWrite(PendingWrite write, Dictionary<string, string?> originals, string proxy)
    {
        bool retireLegacy = proxy == ProxyPath && write.After.ContainsKey(LegacyProxyPath);
        if (write.After.Count != InstallPaths.Length + (retireLegacy ? 1 : 0) || write.After["SL-AC.dll"] != null ||
            !IsHash(write.After[proxy])) return false;
        if (proxy == LegacyProxyPath) return write.DisplacedProxies == null;

        var displaced = write.DisplacedProxies;
        if (originals[ProxyPath] != null || (retireLegacy &&
            (originals[LegacyProxyPath] != null || write.After[LegacyProxyPath] != null || displaced?.ContainsKey(LegacyProxyPath) != true)))
            return false;
        if (write.Before[ProxyPath] != null && !FileOps.HashEquals(write.Before[ProxyPath], write.After[ProxyPath]) &&
            displaced?.ContainsKey(ProxyPath) != true) return false;
        return displaced == null || (displaced.Count != 0 && displaced.All(file => file.Key is ProxyPath or LegacyProxyPath &&
            IsHash(file.Value) && FileOps.HashEquals(write.Before.GetValueOrDefault(file.Key), file.Value)));
    }

    private static bool ValidPatch(PatchIdentity patch, bool completed) =>
        Enum.IsDefined(patch.Mode) && (patch.Mode != LoaderMode.Upstream || patch.PlayerSha256 != null) &&
        IsHash(patch.UnityHash) && IsHash(patch.Tools) && Guid.TryParseExact(patch.Attempt, "N", out _) &&
        (patch.PlayerSha256 == null || patch.ModPatchVersion != null && IsHash(patch.PlayerSha256)) &&
        (patch.GameVersion == null || Version.TryParse(patch.GameVersion, out _)) &&
        (patch.ModPatchVersion == null ? patch.PatchInfoSha256 == null :
            !string.IsNullOrWhiteSpace(patch.ModPatchVersion) && IsHash(patch.PatchInfoSha256)) &&
        (completed
            ? !string.IsNullOrWhiteSpace(patch.UnityVersion) && patch.MetadataVersion > 0 && patch.Candidates == null && patch.VerifiedReceiptSha256 == null
            : (patch.Candidates == null || patch.Candidates.Count > 0 && ValidMap(patch.Candidates, PatchPaths) &&
                patch.Candidates.Values.All(value => value != null)) &&
                (patch.VerifiedReceiptSha256 == null || patch.Candidates != null && IsHash(patch.VerifiedReceiptSha256)));
    private static bool ValidMap(Dictionary<string, string?>? map, IEnumerable<string> allowed) =>
        map != null && map.All(file => allowed.Contains(file.Key, StringComparer.Ordinal) && (file.Value == null || IsHash(file.Value)));
    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private void Save(State state) => FileOps.WriteJson(StatePath, state with
    {
        Schema = state.FallbackInputs != null ? 5 :
            state.Schema >= 4 || state.Patch?.ModPatchVersion != null || state.PendingPatch?.ModPatchVersion != null ||
            state.PendingPatch?.Candidates != null ? 4 : state.Hashes.ContainsKey(ProxyPath) ? 3 : 2,
        ModdedValues = state.Modded
    });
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

    private void VerifyFallback(State state, RuntimeFallback fallback)
    {
        if (state.Patch != null || state.Write != null || state.PendingPatch != null || state.Refresh != null ||
            !FileOps.HashEquals(state.Modded.GetValueOrDefault(ModdingPackage.Player), fallback.Files[ModdingPackage.Player]))
            throw new IOException("Runtime startup preparation is incomplete.");
        VerifyObservation(fallback.Files);
        if (!File.Exists(Live(RuntimeInstallation.CompatibilityLayer)))
            throw new PatchFallbackUnavailableException("The SCP:SL compatibility layer is missing.");
    }

    public void VerifyLaunch(Action<string> log, LoaderMode mode = LoaderMode.Standalone, RuntimeFallback? fallback = null)
    {
        EnsureIdle();
        var state = LoadComplete();
        if (fallback != null && mode == LoaderMode.Standalone) VerifyFallback(state, fallback);
        else if (fallback != null || state.Patch?.PlayerSha256 == null || state.Patch.Mode != mode || state.Patch.LegacyStandalone ||
            state.Write != null || state.PendingPatch != null || state.Refresh != null)
            throw new IOException("Game preparation is incomplete.");
        else
        {
            RequireHash(Live(ModdingPackage.Player), state.Patch.PlayerSha256);
            RequireHash(Live(GameFileContract.BundleVersionPath), state.Modded[GameFileContract.BundleVersionPath]);
        }
        if (File.Exists(Live(LegacyProxyPath)) || File.Exists(Live(RuntimeInstallation.BootstrapPluginPath)))
            throw new IOException("A legacy proxy or bootstrap plugin appeared during preparation. Restart ModLaunch to check it.");
        if (mode == LoaderMode.Upstream)
        {
            string proxy = state.Modded.GetValueOrDefault(ProxyPath) ?? throw new IOException("The upstream proxy is not installed.");
            RequireHash(Live(ProxyPath), proxy);
            RequireHash(Live(RuntimeInstallation.Bootstrap), null);
            var owner = RuntimeInstallation.ReadOwnership(root);
            var layer = owner.Files.SingleOrDefault(file => file.RelativePath == RuntimeInstallation.CompatibilityLayer);
            if (owner.Mode != mode || layer == null || !ArtifactCache.IsHash(owner.CompatibilityArchiveSha256) ||
                owner.InstalledPaths?.Contains(layer.RelativePath) != true)
                throw new IOException("The SCP:SL compatibility layer is missing. Restart ModLaunch to repair it.");
            RequireHash(Live(layer.RelativePath), layer.Sha256);
            RequireHash(Live(FastResources.Receipt), null);
            return;
        }
        RetireProxies(null, log);
        if (!File.Exists(Live(RuntimeInstallation.Bootstrap)))
            throw new FileNotFoundException($"The loader is missing {RuntimeInstallation.Bootstrap}.");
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

    public sealed record PatchIdentity(string Tools, string UnityHash, string UnityVersion, int MetadataVersion, string Attempt)
    {
        public LoaderMode Mode { get; init; }
        // Older standalone workers preserved globalgamemanagers. Finish their journals
        // under the original rules, then require a fresh patch before reuse.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool CorrectBundleVersion { get; init; }
        internal bool LegacyStandalone => Mode == LoaderMode.Standalone && PlayerSha256 != null && !CorrectBundleVersion;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? GameVersion { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ModPatchVersion { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PatchInfoSha256 { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PlayerSha256 { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string?>? Candidates { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? VerifiedReceiptSha256 { get; init; }
    }
    private sealed record PendingWrite(string Kind, Dictionary<string, string?> Before, Dictionary<string, string?> After,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? DisplacedProxies = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ClearPendingMelonLoader = false);
    private sealed record State(int Schema, bool Complete, Dictionary<string, string?> Hashes,
        Dictionary<string, string?>? ModdedValues = null, PatchIdentity? Patch = null, PatchIdentity? PendingPatch = null,
        Dictionary<string, string?>? Refresh = null, PendingWrite? Write = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string?>? FallbackInputs = null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Dictionary<string, string?> Modded => ModdedValues ?? EmptyModded;
        [System.Text.Json.Serialization.JsonIgnore]
        private Dictionary<string, string?> EmptyModded { get; } = new();
    }
}
