using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Crimson.Updates;

/// <summary>
/// Replaces a portable install with a staged build. Every file it touches is first renamed into a backup
/// folder inside the install folder (same volume, so a rename and never a copy), which lets a failure restore
/// the previous build exactly. Files an earlier update installed that the new build no longer ships are
/// removed; anything else in the folder is left alone.
/// </summary>
public static class PortableUpdateApplier
{
    /// <summary>Lists the files the last update installed, one relative path per line.</summary>
    public const string ManifestFileName = ".crimson-files";

    /// <summary>Holds the files being replaced while an update runs; deleted when it finishes.</summary>
    public const string BackupDirectoryName = ".crimson-update-backup";

    /// <summary>A file this update created (no backup) or moved aside (restore from backup).</summary>
    private sealed record Change(string Destination, string? BackupPath);

    public static void Apply(string stagedDirectory, string installDirectory)
    {
        var staged = Normalize(stagedDirectory);
        var install = Normalize(installDirectory);
        if (Overlaps(staged, install))
            throw new ArgumentException("The staged and install folders must not overlap.");
        var backup = Path.Combine(install, BackupDirectoryName);

        RecoverInterrupted(install, backup);

        var newFiles = EnumerateRelative(staged)
            .Where(path => !string.Equals(path, ManifestFileName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (newFiles.Any(path => path.StartsWith(BackupDirectoryName + "/", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The update contains the folder reserved for backups.");
        var newSet = new HashSet<string>(newFiles, StringComparer.OrdinalIgnoreCase);
        var stale = ReadManifest(install)
            .Where(path => !newSet.Contains(path) && File.Exists(Resolve(install, path)))
            .ToList();

        var journal = new List<Change>();
        try
        {
            Directory.CreateDirectory(backup);
            foreach (var path in stale)
                MoveAside(journal, Resolve(install, path), backup, path);
            foreach (var path in newFiles)
            {
                var destination = Resolve(install, path);
                if (File.Exists(destination)) MoveAside(journal, destination, backup, path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                // Journaled first so a copy that fails halfway is deleted again on rollback.
                journal.Add(new Change(destination, null));
                File.Copy(Resolve(staged, path), destination, overwrite: false);
            }
            WriteManifest(install, backup, newFiles, journal);
        }
        catch
        {
            Rollback(journal);
            throw;
        }
        finally
        {
            TryDeleteDirectory(backup);
        }

        foreach (var path in stale) TryPruneEmptyParents(install, Resolve(install, path));
    }

    /// <summary>
    /// A helper that died mid-update leaves the originals in the backup folder. Put them back before starting
    /// again, so a retry never overwrites the only good copy.
    /// </summary>
    private static void RecoverInterrupted(string install, string backup)
    {
        if (!Directory.Exists(backup)) return;
        foreach (var path in EnumerateRelative(backup))
        {
            var destination = Resolve(install, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(Resolve(backup, path), destination, overwrite: true);
        }
        Directory.Delete(backup, recursive: true);
    }

    private static void MoveAside(List<Change> journal, string destination, string backup, string relative)
    {
        var backupPath = Resolve(backup, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        File.Move(destination, backupPath, overwrite: true);
        journal.Add(new Change(destination, backupPath));
    }

    private static void WriteManifest(string install, string backup, List<string> files, List<Change> journal)
    {
        var manifest = Path.Combine(install, ManifestFileName);
        if (File.Exists(manifest)) MoveAside(journal, manifest, backup, ManifestFileName);
        journal.Add(new Change(manifest, null));
        File.WriteAllLines(manifest, files.Order(StringComparer.OrdinalIgnoreCase));
    }

    private static void Rollback(List<Change> journal)
    {
        for (var index = journal.Count - 1; index >= 0; index--)
        {
            var change = journal[index];
            try
            {
                if (change.BackupPath is null) File.Delete(change.Destination);
                else File.Move(change.BackupPath, change.Destination, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Keep restoring the remaining files; the original failure is what the caller sees.
            }
        }
    }

    private static List<string> ReadManifest(string install)
    {
        var path = Path.Combine(install, ManifestFileName);
        if (!File.Exists(path)) return [];
        return File.ReadAllLines(path)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && UpdateArchive.IsSafeRelativePath(line))
            .ToList();
    }

    private static IEnumerable<string> EnumerateRelative(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.OrdinalIgnoreCase);

    private static string Resolve(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!IsWithin(root, full)) throw new InvalidDataException($"Path escapes the update folder: {relative}");
        return full;
    }

    private static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool Overlaps(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase) || IsWithin(first, second) || IsWithin(second, first);

    private static bool IsWithin(string root, string path) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void TryPruneEmptyParents(string install, string file)
    {
        try
        {
            var directory = Path.GetDirectoryName(file);
            while (directory is not null && IsWithin(install, directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
                directory = Path.GetDirectoryName(directory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
