using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

internal sealed class ArtifactCache(HttpClient http, Action<string> log)
{
    internal static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        using var algorithm = SHA256.Create();
        return Convert.ToHexString(algorithm.ComputeHash(file));
    }

    internal static bool IsHash(string? value, int length = 64) =>
        value is not null && value.Length == length && value.All(Uri.IsHexDigit);

    internal static bool Matches(string path, string expected, bool sha512 = false)
    {
        if (!File.Exists(path)) return false;
        using var stream = File.OpenRead(path);
        using HashAlgorithm algorithm = sha512 ? SHA512.Create() : SHA256.Create();
        var actual = Convert.ToHexString(algorithm.ComputeHash(stream));
        return actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    internal static string SafePath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new InvalidDataException($"Invalid relative path: {relative}");
        var parts = relative.Replace('\\', '/').Split('/');
        if (parts.Any(p => p is ".." or "." || p.Length == 0 || p.TrimEnd(' ', '.') != p || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException($"Invalid relative path: {relative}");
        root = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Path escapes its cache directory: {relative}");
        var current = path;
        while (!current.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Symbolic links are not allowed in managed files: {current}");
            current = Path.GetDirectoryName(current) ?? root;
        }
        if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Symbolic links are not allowed in managed cache: {root}");
        return path;
    }

    internal static async Task WriteJsonAsync<T>(string path, T data, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, data, JsonDefaults.Options, ct);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static T ReadJson<T>(string path) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonDefaults.Options) ?? throw new InvalidDataException($"Empty JSON file: {path}");

    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
    {
        // A release's checksum and ZIP can fail independently after GitHub returned
        // its metadata. Retry only a dropped connection, within the original timeout.
        for (int attempt = 0; ; attempt++)
        {
            try { return await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (HttpRequestException ex) when (attempt < 2 && !ct.IsCancellationRequested &&
                url.Contains("/releases/download/", StringComparison.Ordinal) &&
                ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.ConnectionReset })
            {
                log("Release download connection interrupted. Retrying…");
                await Task.Delay(300 * (attempt + 1), ct);
            }
        }
    }

    internal async Task<string> GetTextAsync(string url, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await GetAsync(url, budget.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new InvalidDataException($"Remote manifest is too large: {url}");
        await using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
        using var memory = new MemoryStream();
        var bytes = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(bytes, budget.Token)) > 0)
        {
            if (memory.Length + count > 8 * 1024 * 1024) throw new InvalidDataException("Remote manifest exceeds the size limit.");
            memory.Write(bytes, 0, count);
        }
        return System.Text.Encoding.UTF8.GetString(memory.ToArray());
    }

    internal static string? ApiDigest(JsonElement asset)
    {
        string? value = asset.TryGetProperty("digest", out var digest) ? digest.GetString() : null;
        return value?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true && IsHash(value[7..])
            ? value[7..].ToUpperInvariant() : null;
    }

    internal async Task<string> ReleaseDigestAsync(JsonElement asset, JsonElement[] assets, string url,
        CancellationToken ct, string? knownDigest = null)
    {
        string name = asset.GetProperty("name").GetString()!;
        string? digest = ApiDigest(asset);
        // An unchanged API digest identifies the previously verified bytes.
        if ((digest == null || !FileOps.HashEquals(digest, knownDigest)) &&
            assets.Any(item => item.GetProperty("name").GetString() == name + ".sha256"))
        {
            string checksum = ParseChecksum(await GetTextAsync(url + ".sha256", ct), name);
            if (digest != null && !FileOps.HashEquals(digest, checksum))
                throw new InvalidDataException($"GitHub and the {name} checksum disagree.");
            digest = checksum;
        }
        if (!IsHash(digest)) throw new InvalidDataException($"Missing {name} release digest.");
        return digest!.ToUpperInvariant();
    }

    internal static string ParseChecksum(string text, string asset)
    {
        string[] parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2 || !IsHash(parts[0]) ||
            parts.Length == 2 && parts[1].TrimStart('*') != asset)
            throw new InvalidDataException($"Invalid {asset} SHA-256 sidecar.");
        return parts[0].ToUpperInvariant();
    }

    internal async Task<string> DownloadAsync(string url, string destination, string expectedHash, bool sha512, CancellationToken ct,
        long maximumBytes = 512L * 1024 * 1024)
    {
        if (!IsHash(expectedHash, sha512 ? 128 : 64)) throw new InvalidDataException("The artifact has no valid expected digest.");
        if (Matches(destination, expectedHash, sha512)) return destination;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        log($"Downloading {Path.GetFileName(destination)}...");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            using var response = await GetAsync(url, budget.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > maximumBytes)
                throw new InvalidDataException("Download exceeds its size limit.");
            await using (var source = await response.Content.ReadAsStreamAsync(budget.Token))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                var buffer = new byte[65536];
                int count;
                while ((count = await source.ReadAsync(buffer, budget.Token)) > 0)
                {
                    if (output.Length + count > maximumBytes) throw new InvalidDataException("Download exceeds its size limit.");
                    await output.WriteAsync(buffer.AsMemory(0, count), budget.Token);
                }
                output.Flush(flushToDisk: true);
            }
            if (!Matches(temporary, expectedHash, sha512)) throw new InvalidDataException($"Digest mismatch for {url}; refusing the download.");
            File.Move(temporary, destination, overwrite: true);
            return destination;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static string ExtractVerified(string zipPath, string destination, string? expectedHash = null,
        Func<string, bool>? include = null, Func<string, string>? destinationName = null)
    {
        using var input = File.OpenRead(zipPath);
        string archiveHash = FileOps.Hash(input);
        if (expectedHash != null && !FileOps.HashEquals(archiveHash, expectedHash))
            throw new InvalidDataException($"Digest mismatch for {Path.GetFileName(zipPath)}.");
        if (IsVerifiedExtraction(destination, archiveHash)) return destination;
        input.Position = 0;
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var entries = ValidateArchive(archive, destination);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".staging";
        var outputs = new List<PreparedFile>();
        foreach (var (entry, relative) in entries)
        {
            if (include != null && !include(relative)) continue;
            string output = destinationName?.Invoke(relative) ?? relative;
            string target = SafePath(temporary, output);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target);
            if (new FileInfo(target).Length != entry.Length)
                throw new InvalidDataException($"Incomplete ZIP entry: {relative}.");
            outputs.Add(new PreparedFile(output, Hash(target)));
        }
        if (outputs.Count == 0) throw new InvalidDataException("The ZIP archive is empty.");
        File.WriteAllText(SafePath(temporary, ".extracted.json"),
            JsonSerializer.Serialize(new ExtractionManifest(archiveHash, outputs), JsonDefaults.Options));
        // Keep pre-existing files for diagnosis. Only a complete extraction can become active.
        if (Directory.Exists(destination))
            FileOps.MoveDirectory(destination, destination + ".invalid-" + Guid.NewGuid().ToString("N"));
        FileOps.MoveDirectory(temporary, destination);
        return destination;
    }

    // The release digest identifies the extracted inventory even after its consumed ZIP is removed.
    internal static bool IsVerifiedExtraction(string destination, string archiveHash) =>
        VerifiedInventory(destination, archiveHash) != null;

    internal static List<PreparedFile>? VerifiedInventory(string destination, string archiveHash)
    {
        if (!IsHash(archiveHash)) return null;
        var manifest = SafePath(destination, ".extracted.json");
        if (File.Exists(manifest))
        {
            try
            {
                var existing = ReadJson<ExtractionManifest>(manifest);
                if (string.Equals(existing.ArchiveHash, archiveHash, StringComparison.OrdinalIgnoreCase) && existing.Files is { Count: > 0 } &&
                    existing.Files.All(x => x is not null && IsHash(x.Sha256) && Matches(SafePath(destination, x.RelativePath), x.Sha256)) &&
                    existing.Files.Select(x => x.RelativePath.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).Count() == existing.Files.Count)
                {
                    var expected = existing.Files.Select(x => x.RelativePath.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (ExtractionFiles(destination)
                        .All(x => x == ".extracted.json" || expected.Contains(x))) return existing.Files;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException) { /* Rebuild corrupt cache from the verified archive. */ }
        }
        return null;
    }

    private static IEnumerable<string> ExtractionFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count != 0)
            foreach (string entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                string relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                _ = SafePath(root, relative);
                if (Directory.Exists(entry)) pending.Push(entry);
                else yield return relative;
            }
    }

    // Preparation never extracts the injection proxy. Keeping it only inside the official
    // archive avoids the game's recursive exact-name loader check even after a failed prepare.
    internal static string ExtractMelonRuntime(string zipPath, string stage, string proxyName = "version.dll")
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = ValidateArchive(archive, stage);
        var bootstrap = entries.SingleOrDefault(x => x.Relative.Equals(proxyName, StringComparison.OrdinalIgnoreCase));
        if (bootstrap.Entry is null) throw new InvalidDataException($"The MelonLoader archive has no {proxyName} bootstrap.");
        string bootstrapHash;
        using (var stream = bootstrap.Entry.Open())
        using (var hash = SHA256.Create()) bootstrapHash = Convert.ToHexString(hash.ComputeHash(stream));
        var buffer = new byte[65536];
        foreach (var (entry, relative) in entries)
        {
            if (!relative.StartsWith("MelonLoader/", StringComparison.OrdinalIgnoreCase)) continue;
            // No nested injection proxies are accepted from a changed upstream layout.
            if (IsMelonProxyName(relative))
                throw new InvalidDataException("The MelonLoader archive contains an unexpected nested loader proxy.");
            string target = SafePath(stage, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = entry.Open();
            using var extracted = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            int count;
            while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (extracted.Length + count > entry.Length)
                    throw new InvalidDataException($"Incorrect ZIP entry size: {relative}");
                extracted.Write(buffer, 0, count);
            }
            if (extracted.Length != entry.Length) throw new InvalidDataException($"Incomplete ZIP entry: {relative}");
        }
        return bootstrapHash;
    }

    internal static bool IsMelonProxyName(string path) => Path.GetFileName(path) is { } name &&
        (name.Equals("version.dll", StringComparison.OrdinalIgnoreCase) || name.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase));

    internal static string BootstrapHash(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = ValidateArchive(archive, Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        var bootstrap = entries.SingleOrDefault(x => x.Relative.Equals("version.dll", StringComparison.OrdinalIgnoreCase));
        if (bootstrap.Entry is null) throw new InvalidDataException("The MelonLoader archive has no version.dll bootstrap.");
        using var stream = bootstrap.Entry.Open();
        using var hash = SHA256.Create();
        return Convert.ToHexString(hash.ComputeHash(stream));
    }

    internal static List<(ZipArchiveEntry Entry, string Relative)> ValidateArchive(ZipArchive archive, string root)
    {
        var files = new List<(ZipArchiveEntry, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            int type = (entry.ExternalAttributes >> 16) & 0xF000;
            if (type is not 0 and not 0x8000 and not 0x4000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("ZIP contains a special file.");
            string relative = entry.FullName.Replace('\\', '/').TrimEnd('/');
            if (relative.Length == 0) continue;
            _ = SafePath(root, relative);
            if (!seen.Add(relative)) throw new InvalidDataException($"Duplicate ZIP entry: {relative}");
            if (seen.Count > 20000) throw new InvalidDataException("ZIP contains too many entries.");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            expanded = checked(expanded + entry.Length);
            if (expanded > 2L * 1024 * 1024 * 1024) throw new InvalidDataException("Expanded ZIP exceeds its size limit.");
            files.Add((entry, relative));
        }
        return files;
    }

    private sealed record ExtractionManifest(string ArchiveHash, List<PreparedFile> Files);
}
