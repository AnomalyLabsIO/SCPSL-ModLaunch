using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;

namespace SCPSL.ModLaunch.ModPatch.Headless;

/// <summary>Runs the fork's CLI. Patch selection and application belong to ModPatch.</summary>
internal static class ForkPatchEngine
{
    internal sealed record Prepared(Version GameVersion, string UnityVersion, int MetadataVersion,
        bool MetadataNormalizedForParser, BundleVersionCorrection? BundleVersion, IReadOnlyList<PatchAttempt> Patches,
        IReadOnlyDictionary<string, string> VerifiedFiles);

    internal sealed record LivePatch(string ToolDirectory, string ReceiptPath, string ModPatchVersion, string PatchInfoSha256,
        string OriginalMetadata, string PlayerPath, string PlayerSha256, LoaderMode Mode = LoaderMode.Standalone);

    internal static async Task<Prepared> PrepareAsync(string stage, string manifestPath, string revision,
        LivePatch? live = null)
    {
        string root = live?.ToolDirectory ?? Path.Combine(AppContext.BaseDirectory, "ModPatch");
        var bundle = ModPatchBundle.Read(root, verifyPackage: live == null);
        if (bundle.Capabilities.Contains(ModPatchBundle.TypeTreeEmbeddingCapability, StringComparer.Ordinal))
            throw new InvalidDataException("This ModPatch engine embeds Unity type trees. Use the current ModLaunch package.");
        string executable = FileOps.SafePath(root, ModPatchBundle.Executable);
        // Keep the same definition bytes readable and immutable while the child process opens the file.
        using var manifestFile = File.OpenRead(manifestPath);
        if (live != null)
        {
            if (!bundle.SupportsPatchRecord)
                throw new InvalidDataException("The selected ModPatch bundle does not support the required GameAssembly patch record.");
            using var sha256 = SHA256.Create();
            string actualHash = Convert.ToHexString(sha256.ComputeHash(manifestFile));
            if (!FileOps.HashEquals(actualHash, live.PatchInfoSha256) ||
                !FileOps.HashEquals(FileOps.Hash(executable), bundle.ExecutableSha256) ||
                !string.Equals(FileVersionInfo.GetVersionInfo(executable).ProductVersion, live.ModPatchVersion, StringComparison.Ordinal))
                throw new InvalidDataException("The selected ModPatch executable or patchinfo.json changed before patching.");
            manifestFile.Position = 0;
        }
        using var manifestInput = new StreamReader(manifestFile, leaveOpen: true);
        using var manifest = JsonDocument.Parse(await manifestInput.ReadToEndAsync(),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        string unity = ModPatchBundle.UnityVersion(FileVersionInfo.GetVersionInfo(Path.Combine(stage, "UnityPlayer.dll")).ProductVersion);
        bool upstream = live?.Mode == LoaderMode.Upstream;
        bool preserve = live?.Mode == LoaderMode.Standalone;
        string launcher = live?.PlayerPath ?? StockLauncher(root, manifest.RootElement, unity, revision, bundle);
        using var player = File.OpenRead(launcher);
        string launcherHash = ModdingPackage.VerifyPlayer(player);
        if (live != null && !FileOps.HashEquals(launcherHash, live.PlayerSha256))
            throw new InvalidDataException("The staged player changed before patching.");
        if (upstream && !FileOps.HashEquals(launcherHash, bundle.CleanPlayer(root, unity).Sha256))
            throw new InvalidDataException("The staged player does not match the selected ModPatch clean launcher.");
        var originals = new[] { "SCPSL.exe", "GameAssembly.dll", "UnityPlayer.dll", "SCPSL_Data/il2cpp_data/Metadata/global-metadata.dat", GameFileContract.BundleVersionPath }
            .ToDictionary(path => path, path => FileOps.Hash(FileOps.SafePath(stage, path)), StringComparer.OrdinalIgnoreCase);
        bool samePlayer = FileOps.HashEquals(launcherHash, originals["SCPSL.exe"]);
        if (live == null && samePlayer)
            throw new InvalidDataException("SCPSL.exe already matches the clean launcher. Verify original game files in Steam before preparation.");
        if (live != null && !FileOps.HashEquals(FileOps.Hash(live.OriginalMetadata), originals[SessionTransaction.RuntimeMetadataPath]))
            throw new InvalidDataException("The original metadata does not match the effective patch baseline.");
        string reportPath = live != null ? live.ReceiptPath + ".engine.json" : Path.Combine(Path.GetDirectoryName(stage)!, "modpatch-cli-result.json");
        if (File.Exists(reportPath)) File.Delete(reportPath);
        var runtime = HostRuntime.Resolve();
        Console.WriteLine($"Using {ModPatchBundle.Repository}, source {bundle.SourceSha256}, pattern resources {revision}.");
        // Copy leaves the local player in place. ModPatch 3.2 added --patch-only.
        // Earlier engines accept the same verified player and omit it from modifiedFiles.
        string[] playerArgs = samePlayer && live != null &&
            (bundle.Capabilities.Contains("patch-only") ||
             Version.TryParse(live.ModPatchVersion.Split('+')[0], out var version) && version >= new Version(3, 2, 0))
            ? ["--patch-only"] : ["--clean-launcher", launcher];
        await ToolRunner.RunAsync(executable,
            ["patch", "--game-dir", stage, "--patch-info", manifestPath, .. playerArgs,
             "--metadata-mode", upstream ? "write" : "preserve", "--bundle-version-mode", preserve ? "preserve" : "correct", "--result", reportPath], stage, runtime.DotnetRoot,
            Console.WriteLine, TimeSpan.FromMinutes(10), CancellationToken.None);
        using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
        var result = ValidateResult(report.RootElement, manifest.RootElement, stage, unity, launcherHash, originals,
            preserve, upstream ? live!.OriginalMetadata : null);
        if (live != null)
        {
            string assembly = FileOps.SafePath(stage, "GameAssembly.dll");
            var record = GameAssemblyPatchRecord.Read(assembly)
                ?? throw new InvalidDataException("The patched GameAssembly.dll is missing its ModPatch resource.");
            ValidatePatchRecord(record, report.RootElement, manifest.RootElement, live.ModPatchVersion, live.PatchInfoSha256,
                originals["GameAssembly.dll"]);
        }
        return result;
    }

    internal static void ValidatePatchRecord(GameAssemblyPatchRecord record, JsonElement report, JsonElement manifest,
        string modPatchVersion, string patchInfoSha256, string originalDllSha256)
    {
        if (!FileOps.HashEquals(record.BaseDllSha256, originalDllSha256) ||
            !FileOps.HashEquals(record.PatchInfoSha256, patchInfoSha256) ||
            !string.Equals(record.ModPatchVersion, modPatchVersion, StringComparison.Ordinal) ||
            record.Profile != ReadString(report, "profile") || record.GameVersion != ReadString(report, "gameVersion") ||
            record.UnityVersion != ReadString(report, "unityVersion") || record.MetadataVersion != report.GetProperty("metadataVersion").GetInt32())
            throw new InvalidDataException("The GameAssembly patch record does not match the ModPatch inputs or CLI result.");

        var target = manifest.GetProperty("versionRanges")[report.GetProperty("profileIndex").GetInt32()];
        var definitions = target.GetProperty("methods").GetProperty("patchMethods");
        var outcomes = report.GetProperty("patches");
        var expected = new Dictionary<int, string>();
        for (int index = 0; index < definitions.GetArrayLength(); index++)
            if (ReadString(outcomes[index], "status") == "applied")
                expected.Add(index, definitions[index].GetProperty("name").GetString()!);
        // Earlier index-only stamps are readable for recovery, but a new patch must prove its byte ranges.
        if (record.ConfiguredPatches.Count != expected.Count || record.ConfiguredWrites.Count != expected.Count ||
            record.ConfiguredPatches.Any(write => !expected.TryGetValue(write.Key, out string? name) || name != write.Value))
            throw new InvalidDataException("The GameAssembly patch record does not match the applied ModPatch outcomes.");

        if (target.TryGetProperty("buildTypeOverride", out var configured) && configured.ValueKind != JsonValueKind.Null)
        {
            string? method = ReadString(target.GetProperty("methods").GetProperty("gameVersionMethod"), "name");
            if (record.VersionWrites is [{ Source: "buildTypeOverride" } write] && write.Method == method &&
                write.After == configured.GetByte()) return;
        }
        else if (record.VersionWrites.Count == 0) return;
        throw new InvalidDataException("The GameAssembly patch record has an unexpected version write.");
    }

    internal static Prepared ValidateResult(JsonElement report, JsonElement manifest, string stage, string unity,
        string launcherHash, IReadOnlyDictionary<string, string> originals, bool preserveBundle = false, string? originalMetadata = null)
    {
        if (report.GetProperty("schemaVersion").GetInt32() != 1 || !report.GetProperty("success").GetBoolean() ||
            report.GetProperty("exitCode").GetInt32() != 0 || report.GetProperty("command").GetString() != "patch" ||
            report.GetProperty("stage").GetString() != "complete" ||
            ReadString(report, "metadataMode") != (originalMetadata == null ? "preserve" : "write") ||
            report.GetProperty("unityVersion").GetString() != unity || report.GetProperty("warnings").GetArrayLength() != 0 ||
            report.GetProperty("error").ValueKind != JsonValueKind.Null)
            throw new InvalidDataException("ModPatch returned an incomplete, incompatible, or unsuccessful result.");
        if (!Version.TryParse(report.GetProperty("gameVersion").GetString(), out var version) || version.Build < 0 || version.Revision >= 0)
            throw new InvalidDataException("ModPatch did not identify a numeric game version.");
        if (preserveBundle && (ReadString(report, "bundleVersionMode") != "preserve" ||
            report.TryGetProperty("bundleVersion", out var correction) && correction.ValueKind != JsonValueKind.Null))
            throw new InvalidDataException("ModPatch did not preserve the bundle version.");
        if (report.TryGetProperty("typeTreeEmbedding", out var embedding) && embedding.ValueKind != JsonValueKind.Null)
            throw new InvalidDataException("ModPatch reported a Unity type-tree rewrite.");
        var bundleVersion = preserveBundle ? null : ReadBundleCorrection(report, stage, version, originals);
        var targets = manifest.GetProperty("versionRanges").EnumerateArray().ToArray();
        int index = report.GetProperty("profileIndex").GetInt32();
        if (index < 0 || index >= targets.Length) throw new InvalidDataException("ModPatch returned an invalid profile index.");
        var target = targets[index];
        if (!ModPatchBundle.IsIl2CppProfile(target) ||
            !preserveBundle && ModPatchBundle.LauncherPath(target.GetProperty("cleanLauncherPath").GetString()!).Split('/')[1] != unity ||
            target.GetProperty("metadataVersion").GetInt32() != report.GetProperty("metadataVersion").GetInt32())
            throw new InvalidDataException("ModPatch selected a profile for another Unity or metadata version.");
        var definitions = target.GetProperty("methods").GetProperty("patchMethods").EnumerateArray().ToArray();
        if (target.TryGetProperty("buildTypeOverride", out var buildType) && buildType.ValueKind != JsonValueKind.Null)
        {
            if (buildType.ValueKind != JsonValueKind.Number || !buildType.TryGetByte(out _) ||
                !target.GetProperty("methods").TryGetProperty("gameVersionMethod", out var versionMethod) ||
                versionMethod.ValueKind != JsonValueKind.Object || ReadString(versionMethod, "name") is not { Length: > 0 } versionMethodName)
                throw new InvalidDataException("The build-type override lacks a byte value or game-version method.");
            // ModPatch appends this manifest-directed patch after the ordinary method patches.
            definitions = [.. definitions, JsonSerializer.SerializeToElement(new { name = versionMethodName + " (build type override)" })];
        }
        var outcomes = report.GetProperty("patches").EnumerateArray().ToArray();
        if (outcomes.Length != definitions.Length || outcomes.Length == 0) throw new InvalidDataException("ModPatch omitted patch outcomes.");
        var patches = new List<PatchAttempt>();
        for (int i = 0; i < definitions.Length; i++)
        {
            string name = definitions[i].GetProperty("name").GetString()!;
            var outcome = outcomes[i];
            if (outcome.TryGetProperty("source", out var source))
            {
                bool configured = i < target.GetProperty("methods").GetProperty("patchMethods").GetArrayLength();
                if (configured ? source.GetString() != "configured" || outcome.GetProperty("patchMethodIndex").GetInt32() != i ||
                        outcome.GetProperty("name").GetString() != name :
                    source.GetString() != "buildTypeOverride" || outcome.GetProperty("patchMethodIndex").ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException("ModPatch patch identity disagrees with its manifest.");
            }
            else if (outcome.GetProperty("name").GetString() != name)
                throw new InvalidDataException("ModPatch patch outcome order disagrees with its manifest.");
            string? status = outcomes[i].GetProperty("status").GetString();
            string mapped;
            if (status == "applied") mapped = "applied";
            else if (status == "skipped-fallback" && definitions[i].TryGetProperty("patchifnotexists", out var condition) &&
                !string.IsNullOrWhiteSpace(condition.GetString())) mapped = "alternative-not-needed";
            else if (status == "skipped-optional" && definitions[i].TryGetProperty("nowarning", out var optional) && optional.GetBoolean() &&
                definitions.Where((_, j) => outcomes[j].GetProperty("status").GetString() == "applied")
                    .Any(other => other.TryGetProperty("patchifnotexists", out var fallback) && fallback.GetString() == name)) mapped = "alternative-selected";
            else throw new InvalidDataException($"Required ModPatch patch was not applied: {name} ({status}).");
            patches.Add(new PatchAttempt(name, mapped, outcomes[i].GetProperty("message").GetString()));
        }
        if (!patches.Any(patch => patch.Status == "applied")) throw new InvalidDataException("ModPatch applied no required patches.");
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verified = originals.ToDictionary(file => file.Key, file => file.Value, StringComparer.Ordinal);
        foreach (var file in report.GetProperty("modifiedFiles").EnumerateArray())
        {
            string absolute = Path.GetFullPath(file.GetProperty("path").GetString()!);
            string relative = Path.GetRelativePath(stage, absolute).Replace('\\', '/');
            if ((relative is not "SCPSL.exe" and not "GameAssembly.dll" &&
                (preserveBundle || relative != GameFileContract.BundleVersionPath) &&
                (originalMetadata == null || relative != SessionTransaction.RuntimeMetadataPath)) || !changed.Add(relative) ||
                !FileOps.SafePath(stage, relative).Equals(absolute, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(file.GetProperty("beforeSha256").GetString(), originals[relative], StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(file.GetProperty("afterSha256").GetString(), FileOps.Hash(absolute), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(file.GetProperty("beforeSha256").GetString(), file.GetProperty("afterSha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"ModPatch reported an unexpected or unverified file change: {relative}.");
            verified[relative] = file.GetProperty("afterSha256").GetString()!;
        }
        bool replacePlayer = !FileOps.HashEquals(originals["SCPSL.exe"], launcherHash);
        bool metadataChanged = originalMetadata != null && GameFileContract.VerifyMetadata(stage, originalMetadata,
            originals[SessionTransaction.RuntimeMetadataPath], target.GetProperty("metadataVersion").GetInt32());
        if (changed.Contains("SCPSL.exe") != replacePlayer || !changed.Contains("GameAssembly.dll") ||
            changed.Contains(SessionTransaction.RuntimeMetadataPath) != metadataChanged ||
            changed.Contains(GameFileContract.BundleVersionPath) != (bundleVersion?.Status == "applied") ||
            !FileOps.Hash(Path.Combine(stage, "SCPSL.exe")).Equals(launcherHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ModPatch did not produce all expected game outputs.");
        foreach (var original in originals.Where(file => !changed.Contains(file.Key)))
            if (!FileOps.Hash(FileOps.SafePath(stage, original.Key)).Equals(original.Value, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"ModPatch changed an input that must remain original: {original.Key}.");
        if (bundleVersion != null)
            patches.Add(new PatchAttempt(GameFileContract.BundleVersionPatchName, bundleVersion.Status,
                $"{bundleVersion.Before} -> {bundleVersion.After} in {GameFileContract.BundleVersionPath} (ModPatch)"));
        return new Prepared(version, unity, report.GetProperty("metadataVersion").GetInt32(),
            report.GetProperty("metadataNormalizedForParser").GetBoolean(), bundleVersion, patches, verified);
    }

    // The retired staged "prepare" command still uses the stock launcher and correction contract.
    private static string StockLauncher(string root, JsonElement manifest, string unity, string revision, ModPatchBundle bundle)
    {
        string relative = ModPatchBundle.SelectLauncher(manifest, unity);
        string launcher;
        if (revision.StartsWith("bundled-", StringComparison.Ordinal))
        {
            if (!bundle.Files.Any(file => file.RelativePath == relative))
                throw new InvalidDataException($"The bundled pattern resources lack a clean launcher for Unity {unity}.");
            launcher = FileOps.SafePath(root, relative);
        }
        else
        {
            if (revision.Length != 40 || !revision.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid pattern revision.");
            string? pinned = bundle.SourceRevision == revision ?
                bundle.Files.FirstOrDefault(file => file.RelativePath == relative)?.Sha256 : null;
            launcher = ToolDownloads.Download($"https://raw.githubusercontent.com/{ModPatchBundle.Repository}/{revision}/Shared_Files/{relative}", pinned);
        }
        return launcher;
    }

    private static BundleVersionCorrection ReadBundleCorrection(JsonElement report, string stage, Version version,
        IReadOnlyDictionary<string, string> originals)
    {
        if (ReadString(report, "bundleVersionMode") != "correct" ||
            !report.TryGetProperty("bundleVersion", out var bundleReport) || bundleReport.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("ModPatch did not report the required Unity bundle-version correction.");
        string bundlePath = FileOps.SafePath(stage, GameFileContract.BundleVersionPath);
        string? reportedBundlePath = ReadString(bundleReport, "path");
        string? beforeBundleVersion = ReadString(bundleReport, "before");
        string? afterBundleVersion = ReadString(bundleReport, "after");
        string? bundleStatus = ReadString(bundleReport, "status");
        if (string.IsNullOrWhiteSpace(reportedBundlePath) || !Path.IsPathFullyQualified(reportedBundlePath) ||
            !bundlePath.Equals(Path.GetFullPath(reportedBundlePath), StringComparison.OrdinalIgnoreCase) ||
            beforeBundleVersion is null || afterBundleVersion is null || bundleStatus is null)
            throw new InvalidDataException("ModPatch returned an invalid Unity bundle-version correction.");
        if (bundleReport.TryGetProperty("typeTreesAdded", out var typeTreesAdded) && typeTreesAdded.ValueKind != JsonValueKind.False)
            throw new InvalidDataException("ModPatch reported a Unity type-tree rewrite or an invalid outcome.");
        string bundleHash = FileOps.Hash(bundlePath);
        var bundleVersion = new BundleVersionCorrection(beforeBundleVersion, afterBundleVersion, bundleStatus, bundleHash);
        bool bundleChanged = !bundleHash.Equals(originals[GameFileContract.BundleVersionPath], StringComparison.OrdinalIgnoreCase);
        if (!bundleVersion.Matches(version.ToString(), bundleHash) || bundleChanged != (bundleStatus == "applied"))
            throw new InvalidDataException("ModPatch's Unity bundle-version outcome does not match the detected version or file change.");
        return bundleVersion;
    }

    private static string? ReadString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

}
