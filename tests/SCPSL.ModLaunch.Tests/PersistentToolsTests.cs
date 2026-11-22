using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class PersistentToolsTests
{
    private static readonly string Old = new('a', 40);
    private static readonly string New = new('b', 40);
    private const string Archive = "SCPSL.ModPatch.dotnet6.0.zip";

    [Fact]
    public async Task MissingMelonLoaderUsesOnlyThePinnedAssetAndNeverReplacesALocalArchive()
    {
        using var game = new TestGame();
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository != null && !File.Exists(Path.Combine(repository.FullName, "SCPSL-ModLaunch.sln")))
            repository = repository.Parent;
        Assert.NotNull(repository);
        const string archive = "MelonLoader-0.7.3.x64.zip";
        string payload = Path.Combine(repository!.FullName, "vendor/MelonLoader", archive);
        const string asset = "https://github.com/LavaGang/MelonLoader/releases/download/v0.7.3/MelonLoader.x64.zip";
        using var handler = new Transport(uri =>
        {
            Assert.Equal(asset, uri.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(payload)) };
        });
        using var http = new HttpClient(handler);
        var resolver = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), http, _ => null, _ => { });
        string installed = await resolver.ResolveMelonArchiveAsync(default);
        Assert.Equal(installed, await resolver.ResolveMelonArchiveAsync(default));
        Assert.Equal(PersistentTools.MelonSha256, FileOps.Hash(installed));
        File.WriteAllBytes(installed, [51]);
        await Assert.ThrowsAsync<InvalidDataException>(() => resolver.ResolveMelonArchiveAsync(default));
        Assert.Equal(new byte[] { 51 }, File.ReadAllBytes(installed));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UpdatesOffUsesLocalEngineAndDefinitionAndRepairsOnlyMissingFiles()
    {
        using var game = new TestGame();
        using var transport = new Transport(_ => throw new InvalidOperationException("Unexpected network request."));
        byte[] package = EnginePackage(Old, "packaged engine", Definition("bundled"));
        var resolver = Resolver(game, transport, package);
        var installed = await resolver.ResolvePatchAsync(false, _ => false, default);
        string engine = Path.Combine(installed.Directory, ModPatchBundle.Executable);
        string definition = Path.Combine(installed.Directory, ModPatchBundle.Manifest);
        File.WriteAllText(engine, "local development engine");
        File.WriteAllText(definition, Definition("locally tuned"));
        var edited = await resolver.ResolvePatchAsync(false, _ => false, default);

        Assert.NotEqual(installed.Fingerprint, edited.Fingerprint);
        Assert.Equal("local development engine", File.ReadAllText(engine));
        Assert.Equal(Definition("locally tuned"), File.ReadAllText(definition));
        File.Delete(engine);
        await resolver.ResolvePatchAsync(false, _ => false, default);
        Assert.Equal("packaged engine", File.ReadAllText(engine));
        Assert.Equal(Definition("locally tuned"), File.ReadAllText(definition));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task OlderUpstreamEngineAndDefinitionOnlyUseGitHubMetadata()
    {
        using var game = new TestGame();
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v9.0.0", new string('3', 64)));
            if (uri.AbsolutePath.EndsWith("/commits")) return Json(new[] { new { sha = New } });
            if (uri.AbsolutePath.Contains("/compare/")) return Json(new { status = "behind" });
            throw new InvalidOperationException(uri.ToString());
        });
        var resolver = Resolver(game, transport, EnginePackage(Old, "local development engine", Definition("bundled")));
        var baseline = await resolver.ResolvePatchAsync(false, _ => false, default);
        var checkedTools = await resolver.ResolvePatchAsync(true, _ => throw new InvalidOperationException(), default);
        Assert.Equal(baseline, checkedTools);
        Assert.Equal(4, transport.Requests.Count);
        Assert.All(transport.Requests, uri => Assert.Equal("api.github.com", uri.Host));
    }

    [Fact]
    public async Task DefinitionUpdatePromptsForALocalEditAndLeavesTheEngineAlone()
    {
        using var game = new TestGame();
        string remoteDefinition = Definition("new upstream definition");
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (uri.AbsolutePath.EndsWith("/commits")) return Json(new[] { new { sha = New } });
            if (uri.AbsolutePath.Contains("/compare/")) return Json(new { status = "ahead" });
            if (uri.AbsolutePath.EndsWith("/patchinfo.json")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(remoteDefinition) };
            throw new InvalidOperationException(uri.ToString());
        });
        var resolver = Resolver(game, transport, EnginePackage(Old, "packaged engine", Definition("bundled")));
        var installed = await resolver.ResolvePatchAsync(false, _ => false, default);
        string engine = Path.Combine(installed.Directory, ModPatchBundle.Executable);
        string definition = Path.Combine(installed.Directory, ModPatchBundle.Manifest);
        File.WriteAllText(engine, "local development engine");
        File.WriteAllText(definition, Definition("local edit"));

        await Assert.ThrowsAsync<IOException>(() => resolver.ResolvePatchAsync(true, message =>
        {
            Assert.Contains("patchinfo.json", message);
            Assert.Contains(FileOps.Hash(definition), message);
            Assert.Contains(New, message);
            return false;
        }, default));
        Assert.Equal(Definition("local edit"), File.ReadAllText(definition));
        var updated = await resolver.ResolvePatchAsync(true, _ => true, default);
        Assert.Equal(New, updated.DefinitionRevision);
        Assert.Equal(remoteDefinition, File.ReadAllText(definition));
        Assert.Equal("local development engine", File.ReadAllText(engine));
        transport.Requests.Clear();
        await resolver.ResolvePatchAsync(true, _ => throw new InvalidOperationException(), default);
        Assert.DoesNotContain(transport.Requests, uri => uri.Host == "raw.githubusercontent.com");
    }

    [Fact]
    public async Task EngineUpdateRequiresConsentAndDoesNotReplaceTheInstalledDefinition()
    {
        using var game = new TestGame();
        byte[] remote = EnginePackage(New, "new upstream engine", Definition("definition shipped with engine"));
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v4.0.0", PersistentTools.Hash(remote)));
            if (uri.AbsolutePath.EndsWith("/commits")) return Json(new[] { new { sha = Old } });
            if (uri.AbsolutePath.Contains("/compare/")) return Json(new { status = "ahead" });
            if (uri.AbsolutePath.EndsWith(Archive)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remote) };
            throw new InvalidOperationException(uri.ToString());
        });
        var resolver = Resolver(game, transport, EnginePackage(Old, "packaged engine", Definition("bundled")));
        var installed = await resolver.ResolvePatchAsync(false, _ => false, default);
        string engine = Path.Combine(installed.Directory, ModPatchBundle.Executable);
        string definition = Path.Combine(installed.Directory, ModPatchBundle.Manifest);
        File.WriteAllText(engine, "locally rebuilt");
        File.WriteAllText(definition, Definition("local edit"));

        await Assert.ThrowsAsync<IOException>(() => resolver.ResolvePatchAsync(true, message =>
        {
            Assert.Contains(FileOps.Hash(engine), message);
            Assert.Contains("4.0.0", message);
            return false;
        }, default));
        Assert.Equal("locally rebuilt", File.ReadAllText(engine));
        var updated = await resolver.ResolvePatchAsync(true, _ => true, default);
        Assert.Equal(Old, updated.DefinitionRevision);
        Assert.Equal("new upstream engine", File.ReadAllText(engine));
        Assert.Equal(Definition("local edit"), File.ReadAllText(definition));
        transport.Requests.Clear();
        await resolver.ResolvePatchAsync(true, _ => throw new InvalidOperationException(), default);
        Assert.DoesNotContain(transport.Requests, uri => uri.Host == "github.com");
    }

    private static PersistentTools Resolver(TestGame game, Transport transport, byte[] package) =>
        new(Path.Combine(game.Root, ".modlaunch"), new HttpClient(transport, disposeHandler: false),
            name => name == Archive ? new MemoryStream(package) : null, _ => { });

    private static string Definition(string name) => JsonSerializer.Serialize(new
    {
        versionRanges = new[]
        {
            new { cleanLauncherPath = "clean_launchers/6000.4.11f1/SCPSL.exe", methods = new
                { patchMethods = new[] { new { name, patchData = "90", patchPattern = "90" } } } }
        }
    });

    private static byte[] EnginePackage(string revision, string executable, string definition)
    {
        var files = new Dictionary<string, byte[]>
        {
            [ModPatchBundle.Executable] = Encoding.UTF8.GetBytes(executable),
            [ModPatchBundle.Manifest] = Encoding.UTF8.GetBytes(definition)
        };
        var identity = new ModPatchBundle
        {
            SchemaVersion = 2, SourceRepository = ModPatchBundle.Repository, SourceRevision = revision,
            SourceSha256 = PersistentTools.Hash(files[ModPatchBundle.Executable]), TargetFramework = "net6.0-windows",
            RuntimeIdentifier = "win-x64", EntryPoint = ModPatchBundle.Executable, SelfContained = false,
            SingleFile = true, Capabilities = [ModPatchBundle.BundleVersionCapability],
            Files = files.Select(item => new PreparedFile(item.Key, PersistentTools.Hash(item.Value))).ToList()
        };
        files.Add("bundle.json", JsonSerializer.SerializeToUtf8Bytes(identity, JsonDefaults.Options));
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, contents) in files)
                using (var stream = zip.CreateEntry(path).Open()) stream.Write(contents);
        return output.ToArray();
    }

    private static object Release(string tag, string hash) => new
    { tag_name = tag, prerelease = false, draft = false, assets = new[] { new { name = Archive, digest = "sha256:" + hash } } };

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(value)) };

    private sealed class Transport(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }
}
