using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;

namespace SCPSL.ModLaunch.ModPatch.Headless;

/// <summary>Runs the fork's CLI. Patch selection and application belong to ModPatch.</summary>
internal static class ForkPatchEngine
{
    internal sealed record Prepared(Version GameVersion, string UnityVersion, int MetadataVersion,
        bool MetadataNormalizedForParser, BundleVersionCorrection BundleVersion, IReadOnlyList<PatchAttempt> Patches,
        IReadOnlyDictionary<string, string> VerifiedFiles);

    internal sealed record LivePatch(string ToolDirectory, string ReceiptPath, string ModPatchVersion, string PatchInfoSha256,
        string OriginalMetadata);

    internal static async Task<Prepared> PrepareAsync(string stage, string manifestPath, string revision,
        LivePatch? live = null)
    {
        bool writeMetadata = live != null;
        string root = live?.ToolDirectory ?? Path.Combine(AppContext.BaseDirectory, "ModPatch");
        var bundle = ModPatchBundle.Read(root, verifyPackage: !writeMetadata);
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
        string unity = ReadUnityVersion(Path.Combine(stage, "UnityPlayer.dll"));
        var targets = manifest.RootElement.GetProperty("versionRanges").EnumerateArray().ToArray();
        var launcherPaths = targets.Where(IsIl2CppProfile)
            .Select(profile => ModPatchBundle.LauncherPath(profile.GetProperty("cleanLauncherPath").GetString()!))
            .Where(path => path.Split('/')[1] == unity).Distinct(StringComparer.Ordinal).ToArray();
        if (launcherPaths.Length != 1) throw new InvalidDataException($"No unambiguous clean launcher for Unity {unity} in the pattern manifest.");
        string launcher;
        string localLauncher = FileOps.SafePath(root, launcherPaths[0]);
        if (writeMetadata && File.Exists(localLauncher))
        {
            launcher = localLauncher;
        }
        else if (revision.StartsWith("bundled-", StringComparison.Ordinal))
        {
            string relative = launcherPaths[0];
            if (!bundle.Files.Any(file => file.RelativePath == relative))
                throw new InvalidDataException($"The bundled pattern resources lack a clean launcher for Unity {unity}.");
            launcher = FileOps.SafePath(root, relative);
        }
        else
        {
            if (revision.Length != 40 || !revision.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid pattern revision.");
            string? pinned = bundle.SourceRevision == revision ?
                bundle.Files.FirstOrDefault(file => file.RelativePath == launcherPaths[0])?.Sha256 : null;
            launcher = ToolDownloads.Download($"https://raw.githubusercontent.com/{ModPatchBundle.Repository}/{revision}/Shared_Files/{launcherPaths[0]}", pinned);
        }
        ValidateCleanLauncher(launcher);
        string launcherHash = FileOps.Hash(launcher);
        var originals = new[] { "SCPSL.exe", "GameAssembly.dll", "UnityPlayer.dll", "SCPSL_Data/il2cpp_data/Metadata/global-metadata.dat", GameFileContract.BundleVersionPath }
            .ToDictionary(path => path, path => FileOps.Hash(FileOps.SafePath(stage, path)), StringComparer.OrdinalIgnoreCase);
        if (launcherHash.Equals(originals["SCPSL.exe"], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SCPSL.exe already matches the clean launcher. Verify original game files in Steam before preparation.");
        if (live != null && !FileOps.HashEquals(FileOps.Hash(live.OriginalMetadata), originals[SessionTransaction.RuntimeMetadataPath]))
            throw new InvalidDataException("The original metadata does not match the effective patch baseline.");
        string reportPath = live != null ? live.ReceiptPath + ".engine.json" : Path.Combine(Path.GetDirectoryName(stage)!, "modpatch-cli-result.json");
        if (File.Exists(reportPath)) File.Delete(reportPath);
        var runtime = HostRuntime.Resolve();
        Console.WriteLine($"Using {ModPatchBundle.Repository}, source {bundle.SourceSha256}, pattern resources {revision}.");
        await ToolRunner.RunAsync(executable,
            ["patch", "--game-dir", stage, "--patch-info", manifestPath, "--clean-launcher", launcher,
             "--metadata-mode", writeMetadata ? "write" : "preserve", "--bundle-version-mode", "correct", "--result", reportPath], stage, runtime.DotnetRoot,
            Console.WriteLine, TimeSpan.FromMinutes(10), CancellationToken.None);
        using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
        var result = ValidateResult(report.RootElement, manifest.RootElement, stage, unity, launcherHash, originals, live?.OriginalMetadata);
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
        if (record.ConfiguredPatches.Count != expected.Count ||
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
        string launcherHash, IReadOnlyDictionary<string, string> originals, string? originalMetadata = null)
    {
        if (report.GetProperty("schemaVersion").GetInt32() != 1 || !report.GetProperty("success").GetBoolean() ||
            report.GetProperty("exitCode").GetInt32() != 0 || report.GetProperty("command").GetString() != "patch" ||
            report.GetProperty("stage").GetString() != "complete" ||
            report.GetProperty("metadataMode").GetString() != (originalMetadata == null ? "preserve" : "write") ||
            report.GetProperty("unityVersion").GetString() != unity || report.GetProperty("warnings").GetArrayLength() != 0 ||
            report.GetProperty("error").ValueKind != JsonValueKind.Null)
            throw new InvalidDataException("ModPatch returned an incomplete, incompatible, or unsuccessful result.");
        if (!Version.TryParse(report.GetProperty("gameVersion").GetString(), out var version) || version.Build < 0 || version.Revision >= 0)
            throw new InvalidDataException("ModPatch did not identify a numeric game version.");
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
        if ((bundleReport.TryGetProperty("typeTreesAdded", out var typeTreesAdded) && typeTreesAdded.ValueKind != JsonValueKind.False) ||
            (report.TryGetProperty("typeTreeEmbedding", out var embedding) && embedding.ValueKind != JsonValueKind.Null))
            throw new InvalidDataException("ModPatch reported a Unity type-tree rewrite or an invalid outcome.");
        string bundleHash = FileOps.Hash(bundlePath);
        var bundleVersion = new BundleVersionCorrection(beforeBundleVersion, afterBundleVersion, bundleStatus, bundleHash);
        bool bundleChanged = !bundleHash.Equals(originals[GameFileContract.BundleVersionPath], StringComparison.OrdinalIgnoreCase);
        if (!bundleVersion.Matches(version.ToString(), bundleHash) || bundleChanged != (bundleStatus == "applied"))
            throw new InvalidDataException("ModPatch's Unity bundle-version outcome does not match the detected version or file change.");
        var targets = manifest.GetProperty("versionRanges").EnumerateArray().ToArray();
        int index = report.GetProperty("profileIndex").GetInt32();
        if (index < 0 || index >= targets.Length) throw new InvalidDataException("ModPatch returned an invalid profile index.");
        var target = targets[index];
        if (!IsIl2CppProfile(target) ||
            ModPatchBundle.LauncherPath(target.GetProperty("cleanLauncherPath").GetString()!).Split('/')[1] != unity ||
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
            if (outcomes[i].GetProperty("name").GetString() != name) throw new InvalidDataException("ModPatch patch outcome order disagrees with its manifest.");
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
            if ((relative is not "SCPSL.exe" and not "GameAssembly.dll" and not GameFileContract.BundleVersionPath &&
                (originalMetadata == null || relative != SessionTransaction.RuntimeMetadataPath)) || !changed.Add(relative) ||
                !FileOps.SafePath(stage, relative).Equals(absolute, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(file.GetProperty("beforeSha256").GetString(), originals[relative], StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(file.GetProperty("afterSha256").GetString(), FileOps.Hash(absolute), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(file.GetProperty("beforeSha256").GetString(), file.GetProperty("afterSha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"ModPatch reported an unexpected or unverified file change: {relative}.");
            verified[relative] = file.GetProperty("afterSha256").GetString()!;
        }
        bool metadataChanged = originalMetadata != null && VerifyMetadata(stage, originalMetadata, originals, target);
        if (!changed.Contains("SCPSL.exe") || !changed.Contains("GameAssembly.dll") ||
            changed.Contains(GameFileContract.BundleVersionPath) != bundleChanged ||
            changed.Contains(SessionTransaction.RuntimeMetadataPath) != metadataChanged ||
            !FileOps.Hash(Path.Combine(stage, "SCPSL.exe")).Equals(launcherHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ModPatch did not produce all expected game outputs.");
        foreach (var original in originals.Where(file => !changed.Contains(file.Key)))
            if (!FileOps.Hash(FileOps.SafePath(stage, original.Key)).Equals(original.Value, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"ModPatch changed an input that must remain original: {original.Key}.");
        patches.Add(new PatchAttempt(GameFileContract.BundleVersionPatchName, bundleStatus,
            $"{beforeBundleVersion} -> {afterBundleVersion} in {GameFileContract.BundleVersionPath} (ModPatch)"));
        return new Prepared(version, unity, report.GetProperty("metadataVersion").GetInt32(),
            report.GetProperty("metadataNormalizedForParser").GetBoolean(), bundleVersion, patches, verified);
    }

    internal static bool VerifyMetadata(string root, string backup, IReadOnlyDictionary<string, string> originals, JsonElement target)
    {
        const string relative = SessionTransaction.RuntimeMetadataPath;
        byte[] original = File.ReadAllBytes(backup);
        if (!FileOps.HashEquals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)), originals[relative]))
            throw new InvalidDataException("The original metadata backup changed during Patch.");
        byte[] actual = File.ReadAllBytes(FileOps.SafePath(root, relative));
        if (original.Length < 8 || actual.Length != original.Length ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(original) != 0xFAB11BAF ||
            System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(actual.AsSpan(4)) != target.GetProperty("metadataVersion").GetInt32() ||
            !original.AsSpan(0, 4).SequenceEqual(actual.AsSpan(0, 4)) ||
            !original.AsSpan(8).SequenceEqual(actual.AsSpan(8)))
            throw new InvalidDataException("ModPatch changed bytes outside the profile-selected metadata header version.");
        return !original.AsSpan().SequenceEqual(actual);
    }

    private static string? ReadString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static string ReadUnityVersion(string path)
    {
        string value = Regex.Match(FileVersionInfo.GetVersionInfo(path).ProductVersion ?? "", @"^\d+\.\d+\.\d+[abfp]\d+").Value;
        return value.Length > 0 ? value : throw new InvalidDataException("UnityPlayer.dll has no supported Unity identity.");
    }

    private static bool IsIl2CppProfile(JsonElement profile) =>
        !profile.TryGetProperty("backend", out var backend) || backend.ValueKind == JsonValueKind.Null ||
        string.Equals(backend.GetString(), "il2cpp", StringComparison.OrdinalIgnoreCase);

    private static void ValidateCleanLauncher(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
        if (pe.PEHeaders.CoffHeader.Machine != System.Reflection.PortableExecutable.Machine.Amd64 ||
            pe.PEHeaders.PEHeader?.Subsystem != System.Reflection.PortableExecutable.Subsystem.WindowsGui ||
            pe.PEHeaders.CoffHeader.Characteristics.HasFlag(System.Reflection.PortableExecutable.Characteristics.Dll))
            throw new InvalidDataException("The clean launcher is not a Windows x64 GUI executable.");
    }
}
