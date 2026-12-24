using System.Diagnostics;
using SCPSL.ModLaunch.Core.Provisioning;

namespace SCPSL.ModLaunch.Core;

public readonly record struct GameCopyProgress(string FileName, long Copied, long Total, string? Status = null);

public static class GameInstallCopy
{
    private const int BufferSize = 1024 * 1024;
    private sealed record Entry(string Relative, long Length, DateTime LastWrite, FileInfo? Existing = null);
    private sealed record Install(string Source, string Destination, List<string> Directories, List<Entry> Files);
    private static readonly HashSet<string> LocalFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ModdingPackage.Player, FastResources.Executable, "Mods", "Plugins", "UserLibs", "UserData", "MelonLoader",
        LauncherInstallation.ShortcutName, LauncherInstallation.GuiShortcutName, LauncherInstallation.LegacyShortcutName
    };

    private static long FreeSpace(string path) => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;

    public static int Copy(string gameExecutable, string destination, IProgress<GameCopyProgress> progress, CancellationToken ct) =>
        Copy(gameExecutable, destination, progress, ct, FreeSpace);

    internal static int Copy(string gameExecutable, string destination, IProgress<GameCopyProgress> progress,
        CancellationToken ct, Func<string, long> freeSpace) =>
        CopyFiles(Inspect(gameExecutable, destination, false, ct), progress, ct, freeSpace);

    // The open launcher already holds this installation's DirectoryLock.
    public static Task<int> RefreshAsync(string gameExecutable, string destination, IProgress<GameCopyProgress> progress, CancellationToken ct) =>
        RefreshAsync(gameExecutable, destination, progress, ct, FreeSpace);

    internal static Task<int> RefreshAsync(string gameExecutable, string destination, IProgress<GameCopyProgress> progress,
        CancellationToken ct, Func<string, long> freeSpace) =>
        Task.Run(() => Refresh(Inspect(gameExecutable, destination, true, ct), progress, ct, freeSpace), ct);

    private static int Refresh(Install install, IProgress<GameCopyProgress> progress, CancellationToken ct, Func<string, long> freeSpace)
    {
        var backup = new GameFileBackup(install.Destination);
        backup.EnsureIdle();

        var changed = new List<Entry>();
        var timer = Stopwatch.StartNew();
        byte[] source = new byte[BufferSize], local = new byte[BufferSize];
        progress.Report(new("", 0, 0, "Comparing game files…"));
        foreach (var file in install.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (timer.ElapsedMilliseconds >= 80)
            {
                progress.Report(new(file.Relative, 0, 0, "Comparing game files…"));
                timer.Restart();
            }
            var target = new FileInfo(FileOps.SafePath(install.Destination, file.Relative));
            if (!target.Exists) changed.Add(file);
            else if (target.Length != file.Length ||
                !SameContents(FileOps.SafePath(install.Source, file.Relative), target.FullName, source, local, ct))
                changed.Add(file with { Existing = target });
        }
        ct.ThrowIfCancellationRequested();
        // A clean source replaces patched files directly. No installed tool, undo
        // receipt or prior ModLaunch backup is needed to repair an older copy.
        if (changed.Count != 0)
            return CopyFiles(install with { Files = changed }, progress, ct, freeSpace, backup, Finish);
        backup.EnsureIdle();
        Finish();
        return 0;

        void Finish()
        {
            bool Includes(string name) => install.Files.Any(file => file.Relative.Equals(name, StringComparison.OrdinalIgnoreCase));
            string? archived = null, hash = null;
            string receipt = FileOps.SafePath(install.Destination, FastResources.Receipt);
            if (Includes(Path.Combine("SCPSL_Data", "resources.assets")) && File.Exists(receipt))
            {
                hash = FileOps.Hash(receipt);
                archived = RuntimeInstallation.ArchiveFile(install.Destination, FastResources.Receipt, hash);
            }
            try
            {
                if (Includes("GameAssembly.dll")) backup.RecordCleanCopy();
            }
            catch
            {
                if (archived != null && !File.Exists(receipt)) FileOps.CopyVerified(archived, receipt, hash!);
                throw;
            }
        }
    }

    private static bool SameContents(string source, string destination, byte[] left, byte[] right, CancellationToken ct)
    {
        using var input = File.OpenRead(source);
        using var target = File.OpenRead(destination);
        if (input.Length != target.Length) return false;
        int count;
        while ((count = input.Read(left)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            int offset = 0;
            while (offset < count)
            {
                int read = target.Read(right, offset, count - offset);
                if (read == 0) return false;
                offset += read;
            }
            if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count))) return false;
        }
        return true;
    }

    private static Install Inspect(string gameExecutable, string destination, bool refresh, CancellationToken ct)
    {
        var game = new FileInfo(gameExecutable);
        if (!game.Exists || !game.Name.Equals(ModdingPackage.Player, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select SCPSL.exe in the game install you want to copy.");

        string source = game.DirectoryName!;
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        FileOps.RejectLink(source);
        FileOps.RejectLink(game.FullName);
        FileOps.RejectLink(destination);
        if (GameCopySource.Overlaps(source, destination))
            throw new IOException("Choose a separate game install. The source and destination folders cannot contain each other.");
        if (!refresh && !LauncherInstallation.IsLauncherOnly(destination))
            throw new IOException("The destination folder is no longer empty. No files were copied.");
        if (refresh && !File.Exists(FileOps.SafePath(destination, ModdingPackage.Player)))
            throw new IOException("Recover the missing game executable with Launch before copying files.");
        EnsureCleanSource(source);

        var install = new Install(source, destination, [], []);
        Visit(game.Directory!, true);
        if (!File.Exists(game.FullName)) throw new IOException("The selected SCPSL.exe is no longer available.");
        return install;

        void Visit(DirectoryInfo folder, bool top)
        {
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (top && (entry.Name.Equals(LauncherInstallation.ExecutableName, StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.Equals(GameFileBackup.ProxyPath, StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.Equals(".modlaunch", StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.Equals(".modpatch", StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.StartsWith(".modpatch-", StringComparison.OrdinalIgnoreCase) && entry.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.StartsWith(".modlaunch-copy-", StringComparison.OrdinalIgnoreCase) ||
                    refresh && LocalFiles.Contains(entry.Name))) continue;
                FileOps.RejectLink(entry.FullName);
                string relative = Path.GetRelativePath(source, entry.FullName);
                if (entry is DirectoryInfo directory)
                {
                    install.Directories.Add(relative);
                    Visit(directory, false);
                }
                else install.Files.Add(new(relative, ((FileInfo)entry).Length, entry.LastWriteTimeUtc));
            }
        }
    }

    private static void EnsureCleanSource(string source)
    {
        var backup = new GameFileBackup(source);
        backup.EnsureIdle();
        string state = backup.InspectPatch().PatchState;
        // Even an unpatched copy can retain a replacement player. Only verified
        // originals supersede a portable ModPatch journal left over from import.
        if (state is not ("No recorded patch" or "Original files") ||
            state != "Original files" && Present(".modpatch/state.json") ||
            Present(".modpatch.lock") || Present(FastResources.Receipt) ||
            Present(PersistentInstallation.PendingRuntimePath) || Present(PersistentInstallation.LegacyPendingRuntimePath))
            throw new IOException("Choose a clean game install without patches, pending recovery or FastResources changes.");

        bool Present(string relative)
        {
            string path = FileOps.SafePath(source, relative);
            return File.Exists(path) || Directory.Exists(path);
        }
    }

    private static int CopyFiles(Install install, IProgress<GameCopyProgress> progress, CancellationToken ct,
        Func<string, long> freeSpace, GameFileBackup? backup = null, Action? finish = null)
    {
        long total = install.Files.Sum(file => file.Length);
        long available = freeSpace(install.Destination);
        if (available < total)
            throw new IOException($"Not enough free space in {install.Destination}.\nThe game needs {total:N0} bytes. Only {available:N0} bytes are available.");

        // Stage only changed files on this volume. Numbered names keep rollback files separate from game paths.
        ct.ThrowIfCancellationRequested();
        string stage = FileOps.SafePath(install.Destination, $".modlaunch-copy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            var timer = Stopwatch.StartNew();
            byte[] buffer = new byte[BufferSize];
            long copied = 0;
            progress.Report(new(install.Files[0].Relative, 0, total));
            for (int i = 0; i < install.Files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = install.Files[i];
                string original = FileOps.SafePath(install.Source, file.Relative);
                string target = Path.Combine(stage, i.ToString());
                using var input = File.OpenRead(original);
                if (input.Length != file.Length || File.GetLastWriteTimeUtc(original) != file.LastWrite)
                    throw new IOException($"The source file changed during the copy: {file.Relative}");
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    int count;
                    while ((count = input.Read(buffer)) != 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, count);
                        copied += count;
                        if (timer.ElapsedMilliseconds >= 80 || copied == total)
                        {
                            progress.Report(new(file.Relative, copied, total));
                            timer.Restart();
                        }
                    }
                    if (output.Length != file.Length) throw new IOException($"Incomplete copy of {file.Relative}.");
                }
                File.SetLastWriteTimeUtc(target, file.LastWrite);
            }
            ct.ThrowIfCancellationRequested();
            backup?.EnsureIdle();
            Publish(install, stage, finish);
            return install.Files.Count;
        }
        finally
        {
            // If rollback itself failed, retain the originals for recovery.
            if (!Directory.EnumerateFiles(stage, "*.old").Any()) Directory.Delete(stage, recursive: true);
        }
    }

    private static void Publish(Install install, string stage, Action? finish)
    {
        var directories = new Stack<string>();
        var moved = new Stack<(string Path, string? Original)>();
        try
        {
            foreach (string directory in install.Directories)
            {
                string path = FileOps.SafePath(install.Destination, directory);
                if (Directory.Exists(path)) continue;
                Directory.CreateDirectory(path);
                directories.Push(path);
            }
            // Publish the executable last on first install. Refresh never stages it.
            foreach (int i in Enumerable.Range(0, install.Files.Count)
                .OrderBy(i => install.Files[i].Relative.Equals(ModdingPackage.Player, StringComparison.OrdinalIgnoreCase)))
            {
                var file = install.Files[i];
                string target = FileOps.SafePath(install.Destination, file.Relative);
                string staged = Path.Combine(stage, i.ToString());
                if (file.Existing is { } previous)
                {
                    var current = new FileInfo(target);
                    if (!current.Exists || current.Length != previous.Length || current.LastWriteTimeUtc != previous.LastWriteTimeUtc)
                        throw new IOException($"A local file changed during the copy: {file.Relative}");
                    File.Replace(staged, target, staged + ".old");
                    moved.Push((target, staged + ".old"));
                }
                else
                {
                    File.Move(staged, target);
                    moved.Push((target, null));
                }
            }
            // Keep the rollback copies until the old receipt and patch state are retired.
            finish?.Invoke();
        }
        catch
        {
            foreach (var (path, original) in moved)
            {
                if (original == null) File.Delete(path);
                else File.Move(original, path, overwrite: true);
            }
            foreach (string directory in directories)
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            throw;
        }
        foreach (var (_, original) in moved)
            if (original != null) File.Delete(original);
    }
}
