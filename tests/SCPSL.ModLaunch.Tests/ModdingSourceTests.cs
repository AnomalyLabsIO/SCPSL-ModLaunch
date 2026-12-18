using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class ModdingSourceTests
{
    [Fact]
    public async Task LocalDistributionMatchesItsSidecarAndStagesPlayerSeparately()
    {
        using var game = new TestGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        var source = new ModdingSource(game.Root, new ArtifactCache(http, _ => { }),
            name => File.OpenRead(ModdingFeed.Vendor("SCPSL.Modding", name)), _ => { });
        using var package = await source.ResolveAsync(null, false, default);
        var player = package.StagePlayer(game.Stage);
        Assert.Equal(package.PlayerSha256, FileOps.Hash(player));
        var files = package.StageRuntime(game.Stage);
        Assert.DoesNotContain(files, file => file.RelativePath == ModdingPackage.Player);
        Assert.All(RuntimeInstallation.RequiredDistributionPaths, path => Assert.Contains(files, f => f.RelativePath == path));
        Assert.Contains(files, file => file.RelativePath == RuntimeInstallation.Bootstrap);
        Assert.DoesNotContain(files, file => file.RelativePath == GameFileBackup.ProxyPath);
        Assert.Equal(game.Originals["SCPSL.exe"], File.ReadAllBytes(Path.Combine(game.Root, "SCPSL.exe")));
        Assert.Empty(feed.Requests);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReleaseAndOfflineCacheWorkWithoutLoaderVersionChecks(bool digest, bool sidecar)
    {
        using var game = new TestGame();
        using var feed = new ModdingFeed { IncludeDigest = digest, IncludeSidecar = sidecar };
        using var http = new HttpClient(feed);
        var source = feed.Source(game, http);
        feed.Publish("player-b", "another loader");
        using var latest = await source.ResolveAsync(null, true, default);
        Assert.Equal(feed.Tag, latest.Release.Tag);
        Assert.Equal(PersistentTools.Hash(feed.Payload!), latest.Release.ArchiveSha256);
        Assert.Equal("https://api.github.com/repos/AnomalyLabsIO/SCPSL.Modding/releases/latest", feed.Requests[0]);
        Assert.Equal($"https://github.com/AnomalyLabsIO/SCPSL.Modding/releases/download/{feed.Tag}/{ModdingSource.Archive}", feed.Requests.Last());
        feed.Requests.Clear();
        using var offline = await source.ResolveAsync(null, false, default);
        Assert.Equal(latest.Release, offline.Release);
        Assert.Empty(feed.Requests);
        using var same = await source.ResolveAsync(null, true, default);
        Assert.DoesNotContain(feed.Requests, url => url.EndsWith(".zip"));
        feed.Payload = null;
        using var fallback = await source.ResolveAsync(null, true, default);
        Assert.Equal(latest.Release, fallback.Release);
    }

    [Theory]
    [InlineData("bad-digest")]
    [InlineData("wrong-payload")]
    [InlineData("bad-tag")]
    [InlineData("invalid-player")]
    [InlineData("no-digest")]
    [InlineData("bad-sidecar")]
    [InlineData("draft")]
    [InlineData("older-release")]
    [InlineData("prerelease")]
    [InlineData("empty")]
    [InlineData("missing-bootstrap")]
    [InlineData("missing-player")]
    [InlineData("missing-tool")]
    [InlineData("missing-layer")]
    [InlineData("extra-root")]
    [InlineData("proxy")]
    [InlineData("generator-config")]
    [InlineData("generated")]
    [InlineData("traversal")]
    [InlineData("duplicate")]
    public async Task FailedReleaseNeverDisplacesVerifiedCache(string defect)
    {
        using var game = new TestGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        var source = feed.Source(game, http);
        feed.Publish("published", "loader");
        using var previous = await source.ResolveAsync(null, true, default);
        feed.Tag = defect == "bad-tag" ? "" : "next";
        feed.Defect = defect;
        feed.Publish("candidate", "replacement");
        using var rejected = await source.ResolveAsync(null, true, default);
        Assert.Equal(previous.Release, rejected.Release);
        using var retained = await source.ResolveAsync(null, false, default);
        Assert.Equal(previous.Release, retained.Release);
    }

    [Fact]
    public async Task CorruptedCachedBundleIsReplacedFromTheEmbeddedResource()
    {
        using var game = new TestGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        var source = feed.Source(game, http);
        ModdingRelease release;
        using (var package = await source.ResolveAsync(null, false, default)) release = package.Release;
        string zip = Directory.GetFiles(game.Root, "*.zip", SearchOption.AllDirectories).Single();
        File.WriteAllText(zip, "tampered");
        using var repaired = await source.ResolveAsync(null, false, default);
        Assert.Equal(release.ArchiveSha256, FileOps.Hash(zip));
        Assert.Empty(feed.Requests);
    }
}

internal sealed class ModdingFeed : HttpMessageHandler
{
    internal List<string> Requests { get; } = [];
    internal string Tag { get; set; } = "v1.2.3";
    internal bool IncludeSidecar { get; init; } = true;
    internal bool IncludeDigest { get; init; } = true;
    internal string? Defect { get; set; }
    internal byte[]? Payload { get; set; }
    private static readonly byte[] PlayerImage = PatchRecordFixture.Create(null, player: true);
    internal static byte[] Player(string name) => [.. PlayerImage, .. Encoding.UTF8.GetBytes(name)];
    private readonly byte[] bundled = Archive("player", "loader", null);

    internal static string Vendor(string directory, string name)
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository != null && !File.Exists(Path.Combine(repository.FullName, "SCPSL-ModLaunch.sln")))
            repository = repository.Parent;
        return Path.Combine(repository!.FullName, "vendor", directory, name);
    }

    internal Stream? Embedded(string name) => name switch
    {
        ModdingSource.Archive => new MemoryStream(bundled),
        ModdingSource.Archive + ".sha256" => new MemoryStream(Encoding.UTF8.GetBytes(PersistentTools.Hash(bundled))),
        "SCPSL.ModPatch.dotnet6.0.zip" => File.OpenRead(Vendor("ModPatch", name)),
        "adapter-bundled.zip" => new MemoryStream(Zip([("SCPSL-ModLaunch.ModPatch.Headless.exe", "fixture")])),
        _ => null
    };

    internal ModdingSource Source(TestGame game, HttpClient http) =>
        new(Path.Combine(game.Root, ".modlaunch"), new ArtifactCache(http, _ => { }), Embedded, _ => { });

    internal void Publish(string player, string loader) => Payload = Archive(player, loader, Defect);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Add(uri.AbsoluteUri);
        if (Payload == null || !uri.AbsolutePath.Contains("/AnomalyLabsIO/SCPSL.Modding/"))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        string hash = PersistentTools.Hash(Payload);
        HttpContent body;
        if (uri.AbsolutePath.EndsWith("/releases/latest"))
        {
            var assets = new List<object> { new { name = ModdingSource.Archive,
                digest = IncludeDigest && Defect != "no-digest" ? "sha256:" + (Defect == "bad-digest" ? new string('a', 64) : hash) : null } };
            if (IncludeSidecar && Defect != "no-digest") assets.Add(new { name = ModdingSource.Archive + ".sha256" });
            body = new StringContent(JsonSerializer.Serialize(new
                {
                    tag_name = Tag, draft = Defect == "draft", prerelease = Defect == "prerelease", assets,
                    published_at = Defect == "older-release" ? "2025-09-01T00:00:00Z" : "2026-01-01T00:00:00Z"
                }));
        }
        else if (uri.AbsolutePath.EndsWith(".sha256"))
            body = new StringContent(hash + "  " + (Defect == "bad-sidecar" ? "unrelated.zip" : ModdingSource.Archive));
        else body = new ByteArrayContent(Defect == "wrong-payload" ? bundled : Payload);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
    }

    private static byte[] Archive(string player, string loader, string? defect)
    {
        var files = RuntimeInstallation.RequiredDistributionPaths.Select(name =>
            (name, content: name == "MelonLoader/net6/MelonLoader.dll" ? loader : "runtime")).ToList();
        files.Add((ModdingPackage.Player, player));
        switch (defect)
        {
            case "empty": files[0] = (files[0].name, ""); break;
            case "missing-bootstrap": files.RemoveAll(file => file.name == RuntimeInstallation.Bootstrap); break;
            case "missing-player": files.RemoveAll(file => file.name == ModdingPackage.Player); break;
            case "missing-tool": files.RemoveAll(file => file.name == FastResources.Executable); break;
            case "missing-layer": files.RemoveAll(file => file.name.Contains("CompatibilityLayers")); break;
            case "extra-root": files.Add(("Mods/extra.dll", "extra")); break;
            case "proxy": files.Add(("MelonLoader/net6/winhttp.dll", "proxy")); break;
            case "generator-config": files.Add((RuntimeInstallation.GeneratorConfig, "changed")); break;
            case "generated": files.Add(("MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll", "legacy")); break;
            case "traversal": files.Add(("MelonLoader/../outside", "unexpected")); break;
            case "duplicate": files.Add(("scpsl.EXE", "other")); break;
        }
        return Zip(files, defect == "invalid-player");
    }

    private static byte[] Zip(IEnumerable<(string name, string content)> files, bool invalidPlayer = false)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in files)
                using (var entry = zip.CreateEntry(name).Open())
                    entry.Write(name == ModdingPackage.Player && !invalidPlayer ? Player(content) : Encoding.UTF8.GetBytes(content));
        return buffer.ToArray();
    }
}
