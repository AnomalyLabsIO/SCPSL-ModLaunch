using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;

// Use an empty cache for each build. Only verified tools are shipped, never the
// download cache, scratch files, settings, ownership records or game backups.
if (args.Length is < 1 or > 2) throw new ArgumentException("Expected a staging directory and optional sibling project root.");
string stage = Path.GetFullPath(args[0]);
string cache = Path.Combine(stage, "cache");
string release = Path.Combine(stage, "release");
string? projects = args.Length == 2 ? Path.GetFullPath(args[1]) : null;
var patch = Local("SCPSL-ModPatch/artifacts/release", PersistentTools.EngineArchive);
var minimal = Local("SCPSL.Modding/build", ModdingSource.Minimal);
var loader = Local("MelonLoader/Output", ModdingSource.Standalone);

using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
http.DefaultRequestHeaders.UserAgent.ParseAdd("SCPSL-ModLaunch-Packaging/1.0");
http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
var tools = new PersistentTools(cache, http, patch == null ? null : OpenPatch, Console.WriteLine);
// Ship the release definition. Only Update and Launch selects newer revisions.
var engine = await tools.ResolvePatchAsync(patch == null, _ => false, default, updateDefinition: false);
_ = ModPatchBundle.Read(engine.Directory);
Console.WriteLine($"Selected ModPatch {engine.ModPatchVersion}.");
if (minimal != null) await tools.Modding.ImportAsync(minimal.Value.Path, minimal.Value.Hash, default);
else await tools.Modding.ResolveAsync(null, true, default);
if (loader != null) await tools.Modding.ImportAsync(loader.Value.Path, loader.Value.Hash, default);
await tools.Modding.ResolveAsync(ModdingSource.Loader, null, loader != null ? UpdatePolicy.Offline : UpdatePolicy.Update,
    default, forUpstreamLayer: true);
// Seed the pinned upstream fallback too. The cache stores its proxy as inert data until activation.
await tools.Modding.ResolveAsync(ModdingSource.Official, null, UpdatePolicy.Repair, default);

string destination = Path.Combine(release, ".modlaunch");
Directory.CreateDirectory(destination);
FileOps.MoveDirectory(Path.Combine(cache, "tools"), Path.Combine(destination, "tools"));
FileOps.WriteJson(Path.Combine(destination, LauncherDistribution.FileName),
    new LauncherDistribution(patch != null || minimal != null || loader != null));
if (!LauncherInstallation.IsLauncherOnly(release))
    throw new InvalidDataException("The offline distribution is not a valid first-install layout.");

(string Path, string Hash)? Local(string path, string asset)
{
    if (projects == null) return null;
    string zip = Path.Combine(projects, path, asset);
    if (!File.Exists(zip))
    {
        Console.WriteLine($"No local {zip}. Using its public release.");
        return null;
    }
    string hash = ArtifactCache.ParseChecksum(File.ReadAllText(zip + ".sha256"), asset);
    Console.WriteLine($"Using development package {zip} (SHA-256 {hash}).");
    return (zip, hash);
}

Stream OpenPatch(string name)
{
    if (name != PersistentTools.EngineArchive || patch == null) throw new InvalidOperationException();
    var file = File.OpenRead(patch.Value.Path);
    if (!FileOps.HashEquals(FileOps.Hash(file), patch.Value.Hash))
    {
        file.Dispose();
        throw new InvalidDataException($"Digest mismatch for {name}.");
    }
    file.Position = 0;
    return file;
}
