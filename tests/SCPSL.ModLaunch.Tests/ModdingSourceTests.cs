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
        var source = feed.Source(game, http);
        string zip = ModdingFeed.Vendor("SCPSL.Modding", ModdingSource.Archive);
        string digest = ArtifactCache.ParseChecksum(File.ReadAllText(zip + ".sha256"), ModdingSource.Archive);
        Assert.True(ArtifactCache.Matches(zip, digest));
        game.Write($".modlaunch/tools/SCPSL.Modding/{digest}.zip", File.ReadAllBytes(zip));
        FileOps.WriteJson(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"), new RuntimeOwnership { Fingerprint = digest });
        var package = await source.ResolveAsync(null, false, default);
        var player = package.StagePlayer(game.Stage);
        Assert.Equal(package.PlayerSha256, FileOps.Hash(player));
        var files = package.StageLoader(game.Stage).Append(package.StageFastResources(game.Stage)).ToArray();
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
    public async Task RollingPrereleasesUseOnlyMinimalAndStandaloneAndReuseVerifiedCaches(bool digest, bool sidecar)
    {
        using var game = new TestGame();
        using var feed = new ModdingFeed { IncludeDigest = digest, IncludeSidecar = sidecar };
        using var http = new HttpClient(feed);
        var source = feed.Source(game, http);
        feed.Publish("player-b", "another loader");
        var latest = await source.ResolveAsync(null, true, default);
        var loader = await source.ResolveLoaderAsync(null, true, default);
        Assert.Equal("snapshot-latest", latest.Release.Tag);
        Assert.Equal("standalone-latest", loader.Release.Tag);
        Assert.Equal(PersistentTools.Hash(feed.Payload!), latest.Release.ArchiveSha256);
        Assert.Equal(PersistentTools.Hash(feed.LoaderPayload!), loader.Release.ArchiveSha256);
        Assert.Equal("https://api.github.com/repos/AnomalyLabsIO/SCPSL.Modding/releases/tags/snapshot-latest", feed.Requests[0]);
        Assert.Contains("https://api.github.com/repos/AnomalyLabsIO/MelonLoader/releases/tags/standalone-latest", feed.Requests);
        Assert.Equal(new[]
        {
            "https://github.com/AnomalyLabsIO/SCPSL.Modding/releases/download/snapshot-latest/SCPSL.Modding.Minimal.win-x64.zip",
            "https://github.com/AnomalyLabsIO/MelonLoader/releases/download/standalone-latest/MelonLoader.win-x64.zip"
        }, feed.Requests.Where(url => url.EndsWith(".zip")));
        Assert.Empty(latest.LoaderPaths);
        Assert.Equal(RuntimeInstallation.RequiredLoaderPaths, loader.LoaderPaths);
        feed.Requests.Clear();
        var offline = await source.ResolveAsync(null, false, default);
        var offlineLoader = await source.ResolveLoaderAsync(null, false, default);
        Assert.Equal(latest.Release, offline.Release);
        Assert.Equal(loader.Release, offlineLoader.Release);
        Assert.Empty(feed.Requests);
        var same = await source.ResolveAsync(null, true, default);
        var sameLoader = await source.ResolveLoaderAsync(null, true, default);
        Assert.DoesNotContain(feed.Requests, url => url.EndsWith(".zip"));
        if (digest) Assert.DoesNotContain(feed.Requests, url => url.Contains("/releases/download/"));
        feed.Payload = feed.LoaderPayload = null;
        var fallback = await source.ResolveAsync(null, true, default);
        var fallbackLoader = await source.ResolveLoaderAsync(null, true, default);
        Assert.Equal(latest.Release, fallback.Release);
        Assert.Equal(loader.Release, fallbackLoader.Release);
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
    [InlineData("full-only")]
    [InlineData("loader-in-minimal")]
    [InlineData("empty")]
    [InlineData("missing-player")]
    [InlineData("missing-tool")]
    [InlineData("extra-root")]
    [InlineData("traversal")]
    [InlineData("duplicate")]
    [InlineData("missing-bootstrap", true)]
    [InlineData("missing-layer", true)]
    [InlineData("player-in-loader", true)]
    [InlineData("tool-in-loader", true)]
    [InlineData("proxy", true)]
    [InlineData("nested-runtime", true)]
    [InlineData("generator-config", true)]
    [InlineData("generated", true)]
    [InlineData("bad-digest", true)]
    [InlineData("wrong-payload", true)]
    [InlineData("bad-sidecar", true)]
    [InlineData("bad-tag", true)]
    [InlineData("older-release", true)]
    [InlineData("traversal", true)]
    [InlineData("duplicate", true)]
    public async Task FailedReleaseNeverDisplacesVerifiedCache(string defect, bool loader = false)
    {
        using var game = new TestGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        var source = feed.Source(game, http);
        Task<ModdingPackage> Resolve(bool check) => loader ? source.ResolveLoaderAsync(null, check, default) :
            source.ResolveAsync(null, check, default);
        feed.Publish("published", "loader");
        var previous = await Resolve(true);
        Assert.NotNull(previous.Release.Tag);
        feed.Defect = defect;
        feed.Publish("candidate", "replacement");
        var rejected = await Resolve(true);
        Assert.Equal(previous.Release, rejected.Release);
        var retained = await Resolve(false);
        Assert.Equal(previous.Release, retained.Release);
        Assert.DoesNotContain(feed.Requests, url => url.EndsWith(ModdingSource.Archive));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyFullCacheAndPendingInstallationSurviveIndependentMigration(bool loaderFirst)
    {
        using var game = new TestGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        var source = feed.Source(game, http);
        var full = ModdingFeed.Archive("previous player", "previous loader");
        var legacy = new ModdingRelease("v1.0.0", PersistentTools.Hash(full));
        game.Write($".modlaunch/tools/SCPSL.Modding/{legacy.ArchiveSha256}.zip", full);
        FileOps.WriteJson(Path.Combine(game.Root, ".modlaunch/tools/SCPSL.Modding/release.json"), legacy);
        var pendingPath = Path.Combine(game.Root, PersistentInstallation.PendingRuntimePath);
        FileOps.WriteJson(pendingPath, legacy);
        var pending = RuntimeRelease.ReadPending(pendingPath);
        Assert.Equal(new RuntimeRelease(legacy, legacy), pending);
        feed.Publish(loaderFirst ? null : "new player", loaderFirst ? "new loader" : null);
        var resumed = await source.ResolveAsync(pending.Modding, true, default);
        var resumedLoader = await source.ResolveLoaderAsync(pending.MelonLoader, true, default);
        Assert.Equal(legacy, resumed.Release);
        Assert.Equal(legacy, resumedLoader.Release);
        Assert.Empty(feed.Requests);

        var modding = await source.ResolveAsync(null, true, default);
        var loader = await source.ResolveLoaderAsync(null, true, default);
        Assert.Equal(legacy, loaderFirst ? modding.Release : loader.Release);
        Assert.Equal(loaderFirst ? "standalone-latest" : "snapshot-latest", (loaderFirst ? loader : modding).Release.Tag);
        Assert.Single(feed.Requests.Where(url => url.EndsWith(".zip")));
        feed.Requests.Clear();
        var offline = await source.ResolveAsync(null, false, default);
        var offlineLoader = await source.ResolveLoaderAsync(null, false, default);
        Assert.Equal(modding.Release, offline.Release);
        Assert.Equal(loader.Release, offlineLoader.Release);
        Assert.Empty(feed.Requests);
        Assert.Equal(ModdingFeed.Player(loaderFirst ? "previous player" : "new player"),
            File.ReadAllBytes(offline.StagePlayer(game.Stage)));
        var dll = offlineLoader.StageLoader(game.Stage).Single(f => f.RelativePath == "MelonLoader/net6/MelonLoader.dll");
        Assert.Equal(loaderFirst ? "new loader" : "previous loader", File.ReadAllText(Path.Combine(game.Stage, dll.RelativePath)));
    }

    [Fact]
    public async Task CorruptedStandaloneIsRepairedWithoutFetchingTheMinimalZipAgain()
    {
        using var game = new TestGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        var source = feed.Source(game, http);
        feed.Publish("published", "loader");
        var modding = await source.ResolveAsync(null, true, default);
        await source.ResolveLoaderAsync(null, true, default);
        string digest = PersistentTools.Hash(feed.LoaderPayload!);
        string path = Directory.GetFiles(Path.Combine(game.Root, ".modlaunch/tools/MelonLoader"), "MelonLoader.dll", SearchOption.AllDirectories).Single();
        File.WriteAllText(path, "damaged");
        feed.Requests.Clear();
        await Assert.ThrowsAsync<IOException>(() => source.ResolveLoaderAsync(null, false, default));
        Assert.Empty(feed.Requests);
        var same = await source.ResolveAsync(null, true, default);
        var repaired = await source.ResolveLoaderAsync(null, true, default);
        Assert.Equal(modding.Release, same.Release);
        Assert.Equal(digest, repaired.Release.ArchiveSha256);
        Assert.Equal("loader", File.ReadAllText(path));
        Assert.EndsWith("/MelonLoader.win-x64.zip", Assert.Single(feed.Requests.Where(url => url.EndsWith(".zip"))));
    }

    [Fact]
    public async Task ExtractedPackagesWorkWithoutArchivesAndChangesDuringStagingAreRejected()
    {
        using var game = new TestGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        var source = feed.Source(game, http);
        await ModdingFeed.InstallOffline(game, source);
        Assert.Empty(Directory.GetFiles(Path.Combine(game.Root, ".modlaunch"), "*.zip", SearchOption.AllDirectories));
        var minimal = await source.ResolveAsync(null, false, default);
        var loader = await source.ResolveLoaderAsync(null, false, default);
        Assert.Equal(ModdingFeed.Player("player"), File.ReadAllBytes(minimal.StagePlayer(game.Stage)));
        Assert.Equal(RuntimeInstallation.RequiredLoaderPaths, loader.StageLoader(game.Stage).Select(f => f.RelativePath));
        string tool = Directory.GetFiles(Path.Combine(game.Root, ".modlaunch"), FastResources.Executable, SearchOption.AllDirectories).Single();
        File.WriteAllText(tool, "changed");
        Assert.Throws<InvalidDataException>(() => minimal.StageFastResources(game.Stage));
        var missing = await Assert.ThrowsAsync<IOException>(() => source.ResolveAsync(null, false, default));
        Assert.Contains("SCPSL-ModLaunch ZIP", missing.Message);
        Assert.Equal(loader.Release, (await source.ResolveLoaderAsync(null, false, default)).Release);
        Assert.Empty(feed.Requests);
    }
}

internal sealed class ModdingFeed : HttpMessageHandler
{
    internal List<string> Requests { get; } = [];
    internal bool IncludeSidecar { get; init; } = true;
    internal bool IncludeDigest { get; init; } = true;
    internal string? Defect { get; set; }
    internal byte[]? Payload { get; set; }
    internal byte[]? LoaderPayload { get; set; }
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

    internal static async Task InstallOffline(TestGame game, ModdingSource source)
    {
        foreach (var (asset, bytes) in new[] { (ModdingSource.Minimal, Archive("player", null)), (ModdingSource.Standalone, Archive(null, "loader")) })
        {
            string zip = Path.Combine(game.Stage, asset);
            Directory.CreateDirectory(game.Stage);
            File.WriteAllBytes(zip, bytes);
            await source.ImportAsync(zip, PersistentTools.Hash(bytes), default);
            File.Delete(zip);
        }
    }

    internal ModdingSource Source(TestGame game, HttpClient http) =>
        new(Path.Combine(game.Root, ".modlaunch"), new ArtifactCache(http, _ => { }), _ => { });

    internal void Publish(string? player = null, string? loader = null, string tool = "runtime")
    {
        if (player != null) Payload = Archive(player, null, Defect, tool);
        if (loader != null) LoaderPayload = Archive(null, loader, Defect);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Add(uri.AbsoluteUri);
        bool loader = uri.AbsolutePath.Contains("/AnomalyLabsIO/MelonLoader/");
        string name = loader ? ModdingSource.Standalone : ModdingSource.Minimal;
        string tag = loader ? "standalone-latest" : "snapshot-latest";
        byte[]? payload = loader ? LoaderPayload : Payload;
        if (payload == null || !loader && !uri.AbsolutePath.Contains("/AnomalyLabsIO/SCPSL.Modding/"))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        string hash = PersistentTools.Hash(payload);
        HttpContent body;
        if (uri.AbsolutePath.EndsWith("/releases/tags/" + tag))
        {
            var assets = new List<object>();
            if (!loader) assets.Add(new { name = ModdingSource.Archive, digest = "sha256:" + PersistentTools.Hash(bundled) });
            if (Defect != "full-only") assets.Add(new
            {
                name, updated_at = Defect == "older-release" ? "2026-01-02T00:00:00Z" : "2026-01-03T00:00:00Z",
                digest = IncludeDigest && Defect != "no-digest" ? "sha256:" + (Defect == "bad-digest" ? new string('a', 64) : hash) : null
            });
            if (IncludeSidecar && Defect != "no-digest") assets.Add(new { name = name + ".sha256" });
            body = new StringContent(JsonSerializer.Serialize(new
                {
                    tag_name = Defect == "bad-tag" ? "another-release" : tag, draft = Defect == "draft", prerelease = true,
                    assets, published_at = "2026-01-01T00:00:00Z"
                }));
        }
        else if (uri.AbsolutePath.EndsWith($"/releases/download/{tag}/{name}.sha256"))
            body = new StringContent(hash + "  " + (Defect == "bad-sidecar" ? "unrelated.zip" : name));
        else if (uri.AbsolutePath.EndsWith($"/releases/download/{tag}/{name}"))
            body = new ByteArrayContent(Defect == "wrong-payload" ? bundled : payload);
        else return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
    }

    internal static byte[] Archive(string? player, string? loader, string? defect = null, string tool = "runtime", byte[]? layer = null)
    {
        var files = new List<(string name, string content)>();
        if (player != null) files.AddRange([(ModdingPackage.Player, player), (FastResources.Executable, tool)]);
        if (loader != null)
            files.AddRange(RuntimeInstallation.RequiredLoaderPaths.Select(name =>
                (name, name == "MelonLoader/net6/MelonLoader.dll" ? loader : "runtime")));
        if (player == null)
            files.AddRange([
                ("MelonLoader/net35/MelonLoader.dll", "unused"),
                ("MelonLoader/net472/MelonLoader.dll", "unused"),
                ("MelonLoader/Dependencies/NetStandardPatches/System.dll", "unused"),
                ("MelonLoader/Dependencies/MonoBleedingEdgePatches/System.dll", "unused"),
                ("MelonLoader/Dependencies/CompatibilityLayers/IPA.dll", "unused"),
                ("MelonLoader/Dependencies/SupportModules/Mono.dll", "unused"),
                ("MelonLoader/net6/MelonLoader.pdb", "unused")
            ]);
        switch (defect)
        {
            case "empty": files[0] = (files[0].name, ""); break;
            case "missing-bootstrap": files.RemoveAll(file => file.name == RuntimeInstallation.Bootstrap); break;
            case "missing-player": files.RemoveAll(file => file.name == ModdingPackage.Player); break;
            case "missing-tool": files.RemoveAll(file => file.name == FastResources.Executable); break;
            case "missing-layer": files.RemoveAll(file => file.name.Contains("CompatibilityLayers")); break;
            case "loader-in-minimal": files.Add((RuntimeInstallation.Bootstrap, "extra")); break;
            case "player-in-loader": files.Add((ModdingPackage.Player, "extra")); break;
            case "tool-in-loader": files.Add((FastResources.Executable, "extra")); break;
            case "extra-root": files.Add(("Mods/extra.dll", "extra")); break;
            case "proxy": files.Add(("MelonLoader/net6/winhttp.dll", "proxy")); break;
            case "nested-runtime": files.Add(("MelonLoader/net6/unrelated/file.dll", "other")); break;
            case "generator-config": files.Add((RuntimeInstallation.GeneratorConfig, "changed")); break;
            case "generated": files.Add(("MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll", "legacy")); break;
            case "traversal": files.Add(("MelonLoader/../outside", "unexpected")); break;
            case "duplicate": files.Add((files[0].name.ToUpperInvariant(), "other")); break;
        }
        return Zip(files, defect == "invalid-player", layer);
    }

    internal static byte[] Zip(IEnumerable<(string name, string content)> files, bool invalidPlayer = false, byte[]? layer = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in files)
                using (var entry = zip.CreateEntry(name).Open())
                    entry.Write(name == RuntimeInstallation.CompatibilityLayer && layer != null ? layer :
                        name == ModdingPackage.Player && !invalidPlayer && content.Length > 0 ? Player(content) : Encoding.UTF8.GetBytes(content));
        return buffer.ToArray();
    }
}
