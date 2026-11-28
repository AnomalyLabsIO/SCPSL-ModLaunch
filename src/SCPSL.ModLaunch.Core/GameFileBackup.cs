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

    internal (bool HasBackup, string PatchState, string? GameVersion) InspectPatch()
    {
        if (!File.Exists(StatePath)) return (false, "No recorded patch", null);
        var state = ReadState();
        if (!state.Complete) return (false, "Backup incomplete", null);
        if (state.PendingPatch != null || state.Write != null || state.Refresh != null)
            return (true, "Recovery required", null);

        var live = Observe(state.Hashes.Keys);
        if (state.Patch is { } patch &&
            PatchPaths.All(path => live[path] != null && FileOps.HashEquals(live[path], state.Modded[path])) &&
            FileOps.HashEquals(ObserveOne(Live("UnityPlayer.dll")), patch.UnityHash))
            return (true, "Patched", patch.GameVersion);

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
        foreach (var file in state.Refresh ?? []) CheckBackupReplacement(state, file.Key, file.Value);
        foreach (var file in state.Hashes.Where(file => state.Refresh?.ContainsKey(file.Key) != true))
            RequireHash(Original(file.Key), file.Value);
    }

    public void Create() => Create(requireUnstamped: true);

    private void Create(bool requireUnstamped)
    {
        EnsureIdle();
        var state = File.Exists(StatePath) ? ReadState() : null;
        if (state is { Complete: true })
        {
            ValidateRecordedOriginals();
            return;
        }
        var hashes = state?.Hashes ?? PatchPaths.ToDictionary(path => path, path => (string?)FileOps.Hash(Live(path)));
        if (requireUnstamped)
        {
            if (GameAssemblyPatchRecord.Read(Live(GameAssembly)) != null)
                throw new InvalidDataException("GameAssembly.dll is already stamped by ModPatch. Verify the original game files in Steam before creating a backup.");
            RequireHash(Live(GameAssembly), hashes[GameAssembly]);
        }
        if (state == null)
        {
            foreach (string path in PatchPaths)
                if (File.Exists(Original(path)) || Directory.Exists(Original(path)))
                    throw new IOException($"Unrecorded backup already occupies {Original(path)}.");
            state = new State(1, false, hashes);
            Save(state);
        }

        foreach (string path in PatchPaths)
        {
            string original = Original(path);
            if (File.Exists(original)) RequireHash(original, state.Hashes[path]);
            else FileOps.CopyVerified(Live(path), original, state.Hashes[path]!);
        }
        Save(state with { Complete = true });
    }

    internal Task<PatchIdentity> PatchAsync(bool createBackup, string tools, Func<string, Task> patch) =>
        PatchAsync(createBackup, tools, null, null, (receipt, _) => patch(receipt));

    internal Task<PatchIdentity> PatchAsync(bool createBackup, PatchTools tools, Func<string, string, Task> patch) =>
        PatchAsync(createBackup, tools.Fingerprint, tools.ModPatchVersion, tools.PatchInfoSha256, patch);

    private async Task<PatchIdentity> PatchAsync(bool createBackup, string tools, string? modPatchVersion, string? patchInfoSha256,
        Func<string, string, Task> patch)
    {
        EnsureIdle();
        if (createBackup && !IsAvailable()) Create(requireUnstamped: modPatchVersion != null);
        var state = LoadComplete();
        state = FinishRefresh(state);
        state = FinishWrites(state, null);
        state = RecoverPatch(state);
        VerifyOriginals(state);
        var live = Observe(PatchPaths);
        foreach (var file in live)
            if (file.Value == null) throw new FileNotFoundException($"The required game file is missing: {file.Key}.");

        var record = modPatchVersion != null ? GameAssemblyPatchRecord.Read(Live(GameAssembly)) : null;
        RequireHash(Live(GameAssembly), live[GameAssembly]);
        if (record != null && !FileOps.HashEquals(record.BaseDllSha256, state.Hashes[GameAssembly]))
            throw new InvalidDataException("The ModPatch record does not match the retained original GameAssembly.dll. Verify the original game files in Steam.");

        string unity = FileOps.Hash(Live("UnityPlayer.dll"));
        if (state.Patch is { } current && current.Tools == tools && current.UnityHash == unity &&
            live.All(file => state.Modded.TryGetValue(file.Key, out string? hash) && FileOps.HashEquals(file.Value, hash)) &&
            (modPatchVersion == null || record is { HasConfiguredPatches: true } &&
                record.ModPatchVersion == modPatchVersion && FileOps.HashEquals(record.PatchInfoSha256, patchInfoSha256)))
            return current;

        Dictionary<string, string?> candidates = record == null
            ? live.Where(file => !FileOps.HashEquals(file.Value, state.Hashes[file.Key]) &&
                !FileOps.HashEquals(file.Value, state.Modded.GetValueOrDefault(file.Key))).ToDictionary(file => file.Key, file => file.Value)
            : [];
        var pending = new PatchIdentity(tools, unity, "", 0, Guid.NewGuid().ToString("N"))
        {
            ModPatchVersion = modPatchVersion, PatchInfoSha256 = patchInfoSha256,
            Candidates = candidates.Count == 0 ? null : candidates
        };
        string receipt = Receipt(pending.Attempt);
        Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
        foreach (var file in candidates)
            FileOps.CopyVerified(Live(file.Key), Candidate(file.Key), file.Value!);
        VerifyObservation(live);
        var before = live.Where(file => !candidates.ContainsKey(file.Key)).ToDictionary(file => file.Key, file => file.Value);
        state = BeginWrites(state, "patch-inputs", before, before.Keys.ToDictionary(path => path, path => state.Hashes[path]));
        state = FinishWrites(state, null);
        VerifyObservation(PatchInputs(state, pending));
        RequireHash(Live("UnityPlayer.dll"), unity);
        state = state with { PendingPatch = pending, Patch = null };
        Save(state);
        await patch(receipt, PatchInputPath(pending, SessionTransaction.RuntimeMetadataPath));
        return RecoverPatch(state).Patch ?? throw new InvalidDataException("ModPatch did not produce a verified receipt.");
    }

    public void CompleteInstallation(string bootstrap, string bootstrapHash) => CompleteInstallation(bootstrap, bootstrapHash, null);

    internal void CompleteInstallation(string? bootstrap, string bootstrapHash, IReadOnlyDictionary<string, string>? approvedProxies)
    {
        EnsureIdle();
        if (!IsHash(bootstrapHash)) throw new InvalidDataException("The MelonLoader proxy has no valid SHA-256 identity.");
        Func<string, string>? resolveBootstrap = bootstrap == null ? null : _ => bootstrap;
        var state = FinishRefresh(LoadComplete());
        state = FinishWrites(state, resolveBootstrap);
        state = RecoverPatch(state);
        string? legacyProxy = ObserveOne(Live(LegacyProxyPath));
        if ((legacyProxy != null && !FileOps.HashEquals(legacyProxy, approvedProxies?.GetValueOrDefault(LegacyProxyPath))) ||
            state.Modded.ContainsKey(LegacyProxyPath) || state.Hashes.GetValueOrDefault(LegacyProxyPath) != null)
            throw new IOException("The previous version.dll installation must be restored before installing winhttp.dll.");
        if (state.Patch == null || PatchPaths.Any(path => !FileOps.HashEquals(ObserveOne(Live(path)), state.Modded[path])))
            throw new IOException("The patched game files changed before installation completed.");

        string? proxy = ObserveOne(Live(ProxyPath));
        bool ownsProxy = IsOwnedProxy(state, ProxyPath, proxy);
        if ((proxy != null && !ownsProxy &&
                !FileOps.HashEquals(proxy, approvedProxies?.GetValueOrDefault(ProxyPath))) ||
            state.Hashes.GetValueOrDefault(ProxyPath) != null)
            throw new IOException("The existing winhttp.dll is not owned by this ModLaunch installation.");
        RequireHash(Original(ProxyPath), null);
        if (legacyProxy != null) RequireHash(Original(LegacyProxyPath), null);
        if (ownsProxy && proxy != null && !FileOps.HashEquals(proxy, bootstrapHash))
        {
            var replaced = approvedProxies?.ToDictionary(file => file.Key, file => file.Value, StringComparer.Ordinal)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            replaced.TryAdd(ProxyPath, proxy);
            approvedProxies = replaced;
        }
        var displaced = ArchiveDisplacedProxies(approvedProxies);
        var current = RefreshOriginals(ref state, InstallGamePaths, verifyUnchangedBackup: false);
        current[ProxyPath] = proxy;
        state.Hashes[ProxyPath] = null;
        var expected = new Dictionary<string, string?>
        {
            ["SL-AC.dll"] = null,
            [GameFileContract.BootConfigPath] = BootReplacement(state) is { } edited
                ? Convert.ToHexString(SHA256.HashData(edited)) : null
        };
        if (legacyProxy != null)
        {
            current[LegacyProxyPath] = legacyProxy;
            state.Hashes[LegacyProxyPath] = null;
            expected[LegacyProxyPath] = null;
        }
        expected[ProxyPath] = bootstrapHash;
        if (current.All(file => FileOps.HashEquals(file.Value, expected[file.Key])) &&
            expected.All(file => state.Modded.TryGetValue(file.Key, out var hash) && FileOps.HashEquals(hash, file.Value))) return;
        FinishWrites(BeginWrites(state, "install", current, expected, displaced), resolveBootstrap);
    }

    private Dictionary<string, string>? ArchiveDisplacedProxies(IReadOnlyDictionary<string, string>? approvedProxies)
    {
        if (approvedProxies == null || approvedProxies.Count == 0) return null;
        foreach (var (path, hash) in approvedProxies)
        {
            if (path is not (ProxyPath or LegacyProxyPath) || !IsHash(hash))
                throw new InvalidDataException("Invalid MelonLoader proxy migration evidence.");
            RequireHash(Live(path), hash);
        }
        foreach (var (path, hash) in approvedProxies)
        {
            string history = ProxyHistory(path, hash);
            if (ObserveOne(history) == null) FileOps.CopyVerified(Live(path), history, hash);
            else RequireHash(history, hash);
        }
        return approvedProxies.ToDictionary(file => file.Key, file => file.Value, StringComparer.Ordinal);
    }

    internal string? GetInstalledProxyHash()
    {
        if (!File.Exists(StatePath) || ReadState() is not { Complete: true, Write: null, Refresh: null, PendingPatch: null } state)
            return null;
        string? live = ObserveOne(Live(ProxyPath));
        return IsOwnedProxy(state, ProxyPath, live) ? live : null;
    }

    internal IReadOnlySet<string> GetOwnedProxyPaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(StatePath) || ReadState() is not { Complete: true } state) return paths;
        AddProxy(LegacyProxyPath);
        AddProxy(ProxyPath);
        return paths;

        void AddProxy(string path)
        {
            string? live = ObserveOne(Live(path));
            if (IsOwnedProxy(state, path, live) ||
                (live != null && state.Write?.DisplacedProxies?.TryGetValue(path, out string? displaced) == true &&
                    displaced != null && FileOps.HashEquals(live, displaced) &&
                    FileOps.HashEquals(ObserveOne(ProxyHistory(path, displaced)), displaced)))
                paths.Add(path);
        }
    }

    internal bool MigrateLegacyInstallation(string? approvedProxy = null)
    {
        EnsureIdle();
        if (!File.Exists(StatePath) || ReadState() is not { Complete: true } state ||
            (state.Write is { Kind: "install" } current && current.After.ContainsKey(ProxyPath)) ||
            (!state.Modded.ContainsKey(LegacyProxyPath) && state.Write?.Before.ContainsKey(LegacyProxyPath) != true))
            return false;

        string? live = ObserveOne(Live(LegacyProxyPath));
        bool displaced = live != null && !IsOwnedProxy(state, LegacyProxyPath, live);
        if (state.Hashes[LegacyProxyPath] != null ||
            (state.Modded.TryGetValue(LegacyProxyPath, out var modded) &&
                !FileOps.HashEquals(modded, BundledNativeBootstrap.NativeDllSha256)) ||
            (state.Write is { Kind: "install" } install && install.After.TryGetValue(LegacyProxyPath, out var pending) &&
                !FileOps.HashEquals(pending, BundledNativeBootstrap.NativeDllSha256)) ||
            (displaced && !FileOps.HashEquals(live, approvedProxy)))
            throw new IOException("The previous version.dll is unexpected. Use Restore originals to review the game directory.");

        Restore(conflicts =>
        {
            if (displaced && conflicts.Count == 1 && conflicts[0] == LegacyProxyPath)
            {
                ArchiveDisplacedProxies(new Dictionary<string, string> { [LegacyProxyPath] = live! });
                return true;
            }
            throw new IOException("The previous installation has changed files. " +
                "Use Restore originals to review them: " + string.Join(", ", conflicts));
        }, clearPendingMelonLoader: false);
        return true;
    }

    private static bool IsOwnedProxy(State state, string path, string? live) =>
        live != null && (path == ProxyPath || FileOps.HashEquals(live, BundledNativeBootstrap.NativeDllSha256)) &&
        state.Hashes.TryGetValue(path, out var original) && original == null &&
        (FileOps.HashEquals(live, state.Modded.GetValueOrDefault(path)) ||
         state.Write is { Kind: "install" } installing && FileOps.HashEquals(live, installing.After.GetValueOrDefault(path)) ||
         state.Write is { Kind: "restore" } restoring && FileOps.HashEquals(live, restoring.Before.GetValueOrDefault(path)));

    public bool Restore(Func<IReadOnlyList<string>, bool> confirm) => Restore(confirm, clearPendingMelonLoader: true);

    private bool Restore(Func<IReadOnlyList<string>, bool> confirm, bool clearPendingMelonLoader)
    {
        EnsureIdle();
        var state = FinishRefresh(LoadComplete());
        // Explicit Restore can abandon an interrupted install or patch after preflight and confirmation.
        if (state.Write is { Kind: "restore" } restoring)
        {
            if (clearPendingMelonLoader && !restoring.ClearPendingMelonLoader)
            {
                state = state with { Write = restoring with { ClearPendingMelonLoader = true } };
                Save(state);
            }
            FinishWrites(state, null);
            return true;
        }
        if (state.PendingPatch is { VerifiedReceiptSha256: not null }) state = RecoverPatch(state);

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
        var afterRestore = changes.ToDictionary(file => file.Key, file => state.Hashes[file.Key]);
        FinishWrites(BeginWrites(state with { PendingPatch = null }, "restore", before, afterRestore,
            clearPendingMelonLoader: clearPendingMelonLoader), null);
        if (state.PendingPatch is { } abandoned) CleanupAttempt(abandoned);
        return true;
    }

    // Resume an interrupted root write before inspecting game-file hashes for a Steam update.
    public void RecoverInstallation(Func<string>? bootstrap) =>
        RecoverInstallationByHash(bootstrap is null ? null : _ => bootstrap());

    internal bool RecoverInstallationByHash(Func<string, string>? bootstrap, bool deferLegacyMigration = false)
    {
        EnsureIdle();
        if (!File.Exists(StatePath) || ReadState() is not { Complete: true } state) return false;
        if (deferLegacyMigration && IsLegacyInstall(state.Write)) return false;
        state = FinishRefresh(state);
        if (state.Write?.Kind == "install" && bootstrap == null)
            throw new IOException("A previous loader installation is unfinished. Use Launch to complete it or Restore to recover the originals.");
        if (IsLegacyInstall(state.Write))
            throw new IOException("Use Launch to migrate the previous installation or Restore to recover the originals.");
        var write = state.Write;
        state = FinishWrites(state, bootstrap);
        RecoverPatch(state);
        return write != null;
    }

    private State RecoverPatch(State state)
    {
        if (state.PendingPatch is not { } pending) return state;
        string receipt = Receipt(pending.Attempt);
        if (pending.VerifiedReceiptSha256 != null) return PromotePatch(state, pending);

        VerifyOriginals(state);
        var inputs = PatchInputs(state, pending);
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

    private static Dictionary<string, string?> PatchInputs(State state, PatchIdentity attempt) => PatchPaths.ToDictionary(path => path,
        path => attempt.Candidates?.GetValueOrDefault(path) ?? state.Hashes[path]);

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

    private State FinishWrites(State state, Func<string, string>? resolveBootstrap)
    {
        if (state.Write is not { } write) return state;
        if (IsLegacyInstall(write))
            throw new IOException("Use Launch to migrate the previous installation or Restore to recover the originals.");
        VerifyOriginals(state);
        VerifyDisplacedProxies(write);
        if (write.ClearPendingMelonLoader)
        {
            if (Directory.Exists(Live(PersistentInstallation.PendingRuntimePath)))
                throw new IOException("A directory occupies the pending MelonLoader installation file.");
            CheckDestination(PersistentInstallation.PendingRuntimePath);
        }
        var live = Observe(write.After.Keys);
        byte[]? boot = null;
        string? bootstrap = null;
        foreach (var (path, hash) in write.After)
        {
            if (FileOps.HashEquals(live[path], hash)) continue;
            if (!FileOps.HashEquals(live[path], write.Before[path]))
                throw new IOException($"Unexplained change during {write.Kind}: {path}. Use Restore before retrying.");
            CheckDestination(path);
            if (hash == null || write.Kind != "install") continue;
            if (path == ProxyPath)
            {
                if (resolveBootstrap == null)
                    throw new IOException("The pending installation requires its verified winhttp.dll. Use Launch to finish it or Restore to recover the originals.");
                bootstrap = resolveBootstrap(hash);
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
            else if (path == ProxyPath) FileOps.CopyVerified(bootstrap!, Live(path), hash);
            else FileOps.WriteBytes(Live(path), boot!);
            RequireHash(Live(path), hash);
        }

        if (write.Kind == "restore")
        {
            if (write.ClearPendingMelonLoader) File.Delete(Live(PersistentInstallation.PendingRuntimePath));
            if (state.Hashes.TryGetValue(LegacyProxyPath, out var original) && original == null)
                state.Hashes.Remove(LegacyProxyPath);
            state = state with { Patch = null, ModdedValues = [] };
        }
        if (write.Kind == "install")
        {
            foreach (var file in write.After) state.Modded[file.Key] = file.Value;
            if (write.After.ContainsKey(LegacyProxyPath))
            {
                state.Hashes.Remove(LegacyProxyPath);
                state.Modded.Remove(LegacyProxyPath);
            }
        }
        state = state with { Write = null };
        Save(state);
        return state;
    }

    private static bool IsLegacyInstall(PendingWrite? write) =>
        write is { Kind: "install" } && !write.After.ContainsKey(ProxyPath);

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
        if (state.Schema is not (1 or 2 or 3 or 4) || !ValidMap(state.Hashes, AllPaths) ||
            PatchPaths.Any(path => !state.Hashes.TryGetValue(path, out string? hash) || hash == null) ||
            !ValidMap(state.Modded, state.Hashes.Keys) ||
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
            "install" when proxy == ProxyPath => MigrationInstallPaths.AsEnumerable(),
            "install" => LegacyInstallPaths.AsEnumerable(),
            _ => Array.Empty<string>()
        };
        return write.Kind is "restore" or "patch-inputs" or "install" &&
            (!write.ClearPendingMelonLoader || write.Kind == "restore") &&
            ValidMap(write.Before, allowed) && ValidMap(write.After, allowed) &&
            write.Before.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(write.After.Keys) &&
            write.After.Keys.All(originals.ContainsKey) &&
            (write.Kind == "install"
                ? ValidInstallWrite(write, originals, proxy)
                : write.DisplacedProxies == null && write.After.All(file => FileOps.HashEquals(file.Value, originals[file.Key])));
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
        IsHash(patch.UnityHash) && IsHash(patch.Tools) && Guid.TryParseExact(patch.Attempt, "N", out _) &&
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
        Schema = state.Schema == 4 || state.Patch?.ModPatchVersion != null || state.PendingPatch?.ModPatchVersion != null ||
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
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? GameVersion { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ModPatchVersion { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PatchInfoSha256 { get; init; }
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
        Dictionary<string, string?>? Refresh = null, PendingWrite? Write = null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Dictionary<string, string?> Modded => ModdedValues ?? EmptyModded;
        [System.Text.Json.Serialization.JsonIgnore]
        private Dictionary<string, string?> EmptyModded { get; } = new();
    }
}
