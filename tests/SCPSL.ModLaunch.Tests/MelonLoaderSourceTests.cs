using System.Collections.Immutable;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class MelonLoaderSourceTests
{
    [Fact]
    public async Task UsesInstallerFiltersAndSelectsTheExactWindowsReleaseArtifact()
    {
        using var game = new TestGame();
        byte[] archive = MelonLoaderFixture.Archive(2800);
        using var transport = new Transport(uri => uri.AbsolutePath switch
        {
            "/repos/LavaGang/MelonLoader/actions/workflows/5411546/runs" => MelonLoaderFixture.Json(new
            {
                workflow_runs = new[]
                {
                    MelonLoaderFixture.Run(8300, 2799),
                    MelonLoaderFixture.Run(8302, 2801, "0.7.4-ci.9999 | wrong run number"),
                    MelonLoaderFixture.Run(8301, 2800)
                }
            }),
            "/repos/LavaGang/MelonLoader/actions/runs/8301/artifacts" => MelonLoaderFixture.Json(new
            {
                artifacts = new[]
                {
                    MelonLoaderFixture.Artifact(archive, "MelonLoader.Windows.x64.CI.Debug"),
                    MelonLoaderFixture.Artifact(archive),
                    MelonLoaderFixture.Artifact(archive, "MelonLoader.Windows.arm64.CI.Release")
                }
            }),
            "/LavaGang/MelonLoader/actions/runs/8301/MelonLoader.Windows.x64.CI.Release.zip" => Download(archive),
            _ => throw new InvalidOperationException(uri.ToString())
        });
        using var http = new HttpClient(transport);
        var source = new MelonLoaderSource(Path.Combine(game.Root, ".modlaunch"), http, _ => { });

        var build = await source.DownloadLatestAsync(2798, default);

        Assert.NotNull(build);
        Assert.Equal(new Version(0, 7, 4, 2800), build!.Version);
        Assert.Equal(8301L, build.RunId);
        Assert.Equal(PersistentTools.Hash(archive), build.ArchiveSha256, ignoreCase: true);
        Assert.Equal(build, source.FindCached(2800));
        Assert.Equal(build.ProxySha256, FileOps.Hash(source.ResolveProxy(build.ProxySha256)), ignoreCase: true);
        Assert.Equal("winhttp.bin", Path.GetFileName(source.ResolveProxy(build.ProxySha256)));
        Assert.Collection(transport.Requests,
            uri => Assert.Equal("https://api.github.com/repos/LavaGang/MelonLoader/actions/workflows/5411546/runs?branch=alpha-development&event=push&status=success&page=1&per_page=5", uri.AbsoluteUri),
            uri => Assert.Equal("https://api.github.com/repos/LavaGang/MelonLoader/actions/runs/8301/artifacts", uri.GetLeftPart(UriPartial.Path)),
            uri => Assert.Equal("https://nightly.link/LavaGang/MelonLoader/actions/runs/8301/MelonLoader.Windows.x64.CI.Release.zip", uri.AbsoluteUri));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task SkipsExpiredAndDisappearingArtifactsWithinTheCandidateWindow(HttpStatusCode missingStatus)
    {
        using var game = new TestGame();
        byte[] release = MelonLoaderFixture.Archive(2800);
        using var transport = new Transport(uri => uri.AbsolutePath switch
        {
            "/repos/LavaGang/MelonLoader/actions/workflows/5411546/runs" => MelonLoaderFixture.Json(new
            {
                workflow_runs = new[] { MelonLoaderFixture.Run(8303, 2802), MelonLoaderFixture.Run(8302, 2801), MelonLoaderFixture.Run(8301, 2800) }
            }),
            "/repos/LavaGang/MelonLoader/actions/runs/8303/artifacts" => MelonLoaderFixture.Json(new
            { artifacts = new[] { MelonLoaderFixture.Artifact(release, expired: true) } }),
            "/repos/LavaGang/MelonLoader/actions/runs/8302/artifacts" or "/repos/LavaGang/MelonLoader/actions/runs/8301/artifacts" =>
                MelonLoaderFixture.Json(new { artifacts = new[] { MelonLoaderFixture.Artifact(release) } }),
            "/LavaGang/MelonLoader/actions/runs/8302/MelonLoader.Windows.x64.CI.Release.zip" => new(missingStatus),
            "/LavaGang/MelonLoader/actions/runs/8301/MelonLoader.Windows.x64.CI.Release.zip" => Download(release),
            _ => throw new InvalidOperationException(uri.ToString())
        });
        using var http = new HttpClient(transport);
        var source = new MelonLoaderSource(Path.Combine(game.Root, ".modlaunch"), http, _ => { });

        Assert.Equal(2800, (await source.DownloadLatestAsync(2799, default))?.Version.Revision);
        Assert.DoesNotContain(transport.Requests, uri => uri.Host == "nightly.link" && uri.AbsolutePath.Contains("8303"));
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("zip")]
    [InlineData("version")]
    [InlineData("layout")]
    [InlineData("proxy")]
    [InlineData("nested-proxy")]
    [InlineData("generated-file")]
    public async Task RejectsUnverifiedOrIncompatibleDownloadsAsUsableCacheEntries(string defect)
    {
        using var game = new TestGame();
        byte[] download = defect switch
        {
            "zip" => [0x12, 0x34],
            "version" => MelonLoaderFixture.Archive(2801),
            "layout" => MelonLoaderFixture.Archive(2800, "MelonLoader/net6/Il2CppInterop.Runtime.dll"),
            "proxy" => MelonLoaderFixture.Archive(2800, invalidProxy: true),
            "nested-proxy" => MelonLoaderFixture.Archive(2800, extraPath: "MelonLoader/net6/winhttp.dll"),
            "generated-file" => MelonLoaderFixture.Archive(2800, extraPath: "MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll"),
            _ => MelonLoaderFixture.Archive(2800)
        };
        using var transport = new Transport(uri => uri.AbsolutePath switch
        {
            "/repos/LavaGang/MelonLoader/actions/workflows/5411546/runs" => MelonLoaderFixture.Json(new
            { workflow_runs = new[] { MelonLoaderFixture.Run(8301, 2800) } }),
            "/repos/LavaGang/MelonLoader/actions/runs/8301/artifacts" => MelonLoaderFixture.Json(new
            { artifacts = new[] { MelonLoaderFixture.Artifact(defect == "digest" ? [0xff] : download) } }),
            "/LavaGang/MelonLoader/actions/runs/8301/MelonLoader.Windows.x64.CI.Release.zip" => Download(download),
            _ => throw new InvalidOperationException(uri.ToString())
        });
        using var http = new HttpClient(transport);
        var source = new MelonLoaderSource(Path.Combine(game.Root, ".modlaunch"), http, _ => { });

        await Assert.ThrowsAsync<InvalidDataException>(() => source.DownloadLatestAsync(0, default));
        Assert.Null(source.FindCached(0));
        Assert.False(File.Exists(Path.Combine(game.Root, "winhttp.dll")));
    }

    [Fact]
    public async Task SameOrOlderBuildsOnlyRequireRunMetadata()
    {
        using var game = new TestGame();
        using var transport = new Transport(uri => uri.AbsolutePath switch
        {
            "/repos/LavaGang/MelonLoader/actions/workflows/5411546/runs" => MelonLoaderFixture.Json(new
            { workflow_runs = new[] { MelonLoaderFixture.Run(8301, 2800), MelonLoaderFixture.Run(8300, 2799) } }),
            _ => throw new InvalidOperationException(uri.ToString())
        });
        using var http = new HttpClient(transport);
        var source = new MelonLoaderSource(Path.Combine(game.Root, ".modlaunch"), http, _ => { });

        Assert.Null(await source.DownloadLatestAsync(2800, default));
        Assert.Single(transport.Requests);
    }

    private static HttpResponseMessage Download(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class Transport(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            return Task.FromResult(respond(uri));
        }
    }
}

internal static class MelonLoaderFixture
{
    internal static object Run(long id, int build, string? title = null) => new
    {
        id, run_number = build, name = "Build MelonLoader", display_title = title ?? $"0.7.4-ci.{build} | fixture",
        head_branch = "alpha-development", @event = "push", status = "completed", conclusion = "success"
    };

    internal static object Artifact(byte[] archive, string name = "MelonLoader.Windows.x64.CI.Release", bool expired = false) => new
    { name, expired, digest = "sha256:" + PersistentTools.Hash(archive) };

    internal static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(value)) };

    internal static byte[] Archive(int build, string? omit = null, bool invalidProxy = false, string? extraPath = null)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["winhttp.dll"] = invalidProxy ? [1, 2] : Proxy(build),
            ["MelonLoader/net6/MelonLoader.dll"] = Assembly(build),
            ["MelonLoader/net6/MelonLoader.runtimeconfig.json"] = """{"runtimeOptions":{"tfm":"net6.0"}}"""u8.ToArray(),
            ["MelonLoader/net6/MelonLoader.deps.json"] = "{}"u8.ToArray(),
            ["MelonLoader/net6/Il2CppInterop.Runtime.dll"] = [1],
            ["MelonLoader/net6/MelonLoader.NativeHost.dll"] = [2],
            ["MelonLoader/net6/Il2CppInterop.Generator.dll"] = [3],
            ["MelonLoader/net6/AssetsTools.NET.dll"] = [4],
            [MelonGeneratorStartup.RelativePath] = [5]
        };
        if (extraPath != null) files.Add(extraPath, [6]);
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in files)
            {
                if (path == omit) continue;
                var entry = zip.CreateEntry(path);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }
        return output.ToArray();
    }

    internal static byte[] Proxy(int build)
    {
        var image = new BlobBuilder();
        new ProxyImage(build).Serialize(image);
        return image.ToArray();
    }

    private static byte[] Assembly(int build)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("MelonLoader.dll"), metadata.GetOrAddGuid(new Guid(1, 0, 0, new byte[8])), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("MelonLoader"), new Version(0, 7, 4, build), default, default, 0, AssemblyHashAlgorithm.None);
        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder(), deterministicIdProvider: _ => default).Serialize(image);
        return image.ToArray();
    }

    private sealed class ProxyImage(int build) : PEBuilder(
        new PEHeaderBuilder(machine: Machine.Amd64, imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll), _ => default)
    {
        protected override ImmutableArray<Section> CreateSections() =>
            ImmutableArray.Create(new Section(".rdata", SectionCharacteristics.ContainsInitializedData | SectionCharacteristics.MemRead));

        protected override PEDirectoriesBuilder GetDirectories() => new();

        protected override BlobBuilder SerializeSection(string name, SectionLocation location)
        {
            var contents = new BlobBuilder();
            contents.WriteInt32(build);
            return contents;
        }
    }
}
