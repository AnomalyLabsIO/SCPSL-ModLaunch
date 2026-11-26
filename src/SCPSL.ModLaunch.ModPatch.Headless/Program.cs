using System.Text.Json;
using SCPSL.ModLaunch.Core;

namespace SCPSL.ModLaunch.ModPatch.Headless;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.FirstOrDefault() is "patch-live" or "generate-interop")
            return await RunPersistentActionAsync(args);
        var result = new PatchResult();
        string? resultPath = null;
        try
        {
            var options = ParseArguments(args);
            bool skipMelonLoader = options.GetValueOrDefault("--skip-melonloader") == "true";
            string staging = Path.GetFullPath(Required(options, "--game-dir"));
            string patchPath = Path.GetFullPath(Required(options, "--patch-info"));
            resultPath = Path.GetFullPath(Required(options, "--result"));
            result.PatchRevision = options.GetValueOrDefault("--patch-revision", "");
            ToolDownloads.CacheDirectory = Path.GetFullPath(options.GetValueOrDefault("--cache-dir", Path.Combine(staging, ".adapter-work", "downloads")));
            foreach (string relative in new[] { "SCPSL.exe", "GameAssembly.dll", "UnityPlayer.dll", "SCPSL_Data/il2cpp_data/Metadata/global-metadata.dat", GameFileContract.BundleVersionPath })
                RequireRegularFile(staging, relative);
            string metadataPath = Path.Combine(staging, "SCPSL_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
            string originalMetadataHash = ToolDownloads.Hash(metadataPath);
            var game = await ForkPatchEngine.PrepareAsync(staging, patchPath, result.PatchRevision);
            var gameVersion = game.GameVersion;
            result.GameVersion = gameVersion.ToString();
            result.UnityVersion = game.UnityVersion;
            result.Patches.AddRange(game.Patches);
            result.BundleVersion = game.BundleVersion;
            Console.WriteLine($"Prepared SCP:SL {gameVersion}, Unity {game.UnityVersion} with the ModPatch pattern engine.");
            string bundlePath = Path.Combine(staging, GameFileContract.BundleVersionPath);
            Console.WriteLine($"ModPatch Unity bundle version: {game.BundleVersion.Before} -> {game.BundleVersion.After} ({game.BundleVersion.Status}).");

            if (game.MetadataNormalizedForParser && !skipMelonLoader)
            {
                Console.WriteLine("Runtime metadata requires a parser-only normalization; generating compatible MelonLoader assemblies.");
                result.InteropGenerated = MelonInteropAssemblyGenerator.TryGenerate(staging,
                    Path.Combine(staging, "GameAssembly.dll"), metadataPath, game.UnityVersion, game.MetadataVersion, CancellationToken.None);
            }
            if (!ToolDownloads.Hash(metadataPath).Equals(originalMetadataHash, StringComparison.Ordinal))
                throw new InvalidDataException("Runtime metadata changed unexpectedly; staging is invalid.");
            result.Files.Add(new PreparedFile("SCPSL.exe", ToolDownloads.Hash(Path.Combine(staging, "SCPSL.exe"))));
            result.Files.Add(new PreparedFile("GameAssembly.dll", ToolDownloads.Hash(Path.Combine(staging, "GameAssembly.dll"))));
            result.Files.Add(new PreparedFile(GameFileContract.BundleVersionPath, ToolDownloads.Hash(bundlePath)));
            Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
            await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(result, JsonDefaults.Options));
            Console.WriteLine($"Preparation complete: {result.Files.Count} output files; runtime metadata unchanged.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ModPatch preparation failed: {ex}");
            result.Patches.Add(new PatchAttempt("prepare", "failed", ex.Message));
            result.Files.Clear();
            if (resultPath != null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
                    await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(result, JsonDefaults.Options));
                }
                catch (Exception reportError) { Console.Error.WriteLine($"Could not write failure report: {reportError.Message}"); }
            }
            return 1;
        }
    }

    private static async Task<int> RunPersistentActionAsync(string[] args)
    {
        try
        {
            bool patch = args[0] == "patch-live";
            string[] keys = patch
                ? ["--game-dir", "--tool-dir", "--patch-revision", "--cache-dir", "--result", "--modpatch-version",
                    "--patch-info-sha256", "--original-metadata"]
                : ["--game-dir", "--runtime-dir", "--unity-version", "--metadata-version", "--cache-dir"];
            var options = ParseOptions(args, keys);
            string root = Path.GetFullPath(Required(options, "--game-dir"));
            ToolDownloads.CacheDirectory = Path.GetFullPath(Required(options, "--cache-dir"));
            ToolDownloads.PreserveLegacyCache = true;
            const string metadata = SessionTransaction.RuntimeMetadataPath;
            if (patch)
            {
                using var worker = File.Open(FileOps.SafePath(root, ".modlaunch/patch-worker.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                foreach (string relative in GameFileBackup.PatchPaths.Append("UnityPlayer.dll"))
                    RequireRegularFile(root, relative);
                string tools = Path.GetFullPath(Required(options, "--tool-dir"));
                string receipt = Path.GetFullPath(Required(options, "--result"));
                string originalMetadata = Path.GetFullPath(Required(options, "--original-metadata"));
                string originalRelative = Path.GetRelativePath(root, originalMetadata);
                if (!originalRelative.Replace('\\', '/').StartsWith(".modlaunch/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The original metadata must be inside the ModLaunch backup workspace.");
                RequireRegularFile(root, originalRelative);
                var live = new ForkPatchEngine.LivePatch(tools, receipt, Required(options, "--modpatch-version"),
                    Required(options, "--patch-info-sha256"), originalMetadata);
                var game = await ForkPatchEngine.PrepareAsync(root, FileOps.SafePath(tools, ModPatchBundle.Manifest),
                    Required(options, "--patch-revision"), live);
                FileOps.WriteJson(receipt, new PatchResult
                {
                    GameVersion = game.GameVersion.ToString(),
                    UnityVersion = game.UnityVersion,
                    MetadataVersion = game.MetadataVersion,
                    Patches = game.Patches.ToList(),
                    BundleVersion = game.BundleVersion,
                    Files = GameFileBackup.PatchPaths.Select(path => new PreparedFile(path, game.VerifiedFiles[path])).ToList()
                });
                File.Delete(receipt + ".engine.json");
            }
            else
            {
                RequireRegularFile(root, "GameAssembly.dll");
                RequireRegularFile(root, metadata);
                if (!int.TryParse(Required(options, "--metadata-version"), out int version) || version <= 0)
                    throw new ArgumentException("Invalid profile metadata version.");
                MelonInteropAssemblyGenerator.TryGenerate(Path.GetFullPath(Required(options, "--runtime-dir")),
                    FileOps.SafePath(root, "GameAssembly.dll"), FileOps.SafePath(root, metadata), Required(options, "--unity-version"),
                    version, CancellationToken.None, useStockGenerator: true);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void RequireRegularFile(string staging, string relative)
    {
        string path = Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path)) throw new FileNotFoundException($"Staging input missing: {relative}.");
        for (var entry = new FileInfo(path) as FileSystemInfo; entry != null; entry = Directory.GetParent(entry.FullName))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException($"Staging paths must not contain symbolic links: {entry.FullName}.");
            if (Path.GetFullPath(entry.FullName).TrimEnd(Path.DirectorySeparatorChar).Equals(staging.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) break;
        }
    }

    internal static Dictionary<string, string> ParseArguments(string[] args)
    {
        if (args.Length == 0 || args[0] != "prepare" || args.Length % 2 != 1)
            throw new ArgumentException("Usage: prepare --game-dir <staging> --patch-info <json> --result <json> [--patch-revision <sha>] [--cache-dir <path>] [--skip-melonloader <true|false>]");
        string[] known = ["--game-dir", "--patch-info", "--result", "--patch-revision", "--cache-dir", "--skip-melonloader"];
        var options = ParseOptions(args, known);
        if (options.TryGetValue("--skip-melonloader", out string? skip) && skip is not ("true" or "false"))
            throw new ArgumentException("--skip-melonloader must be true or false.");
        return options;
    }

    private static Dictionary<string, string> ParseOptions(string[] args, string[] known)
    {
        if (args.Length % 2 != 1) throw new ArgumentException("An option is missing its value.");
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i += 2)
            if (!known.Contains(args[i]) || !options.TryAdd(args[i], args[i + 1])) throw new ArgumentException($"Unknown or repeated argument: {args[i]}.");
        return options;
    }

    private static string Required(Dictionary<string, string> options, string name) => options.TryGetValue(name, out var value)
        && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"Missing {name}.");
}
