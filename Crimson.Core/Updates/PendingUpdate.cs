using System;
using System.IO;

namespace Crimson.Updates;

/// <summary>
/// Tracks a verified, unpacked update waiting to be installed. The marker is written only after the
/// whole build is staged, so a half-finished download never looks ready.
/// </summary>
public static class PendingUpdate
{
    private const string MarkerFileName = "ready";
    private const string StagedDirectoryName = "staged";

    public static string StagedPath(string workDirectory) => Path.Combine(workDirectory, StagedDirectoryName);

    public static void MarkReady(string workDirectory, ReleaseVersion version) =>
        File.WriteAllText(Path.Combine(workDirectory, MarkerFileName), version.ToString());

    public static void Clear(string workDirectory)
    {
        try { File.Delete(Path.Combine(workDirectory, MarkerFileName)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The staged build to install when it is newer than <paramref name="current"/>, otherwise null.</summary>
    public static string? Find(string workDirectory, ReleaseVersion current)
    {
        try
        {
            var marker = Path.Combine(workDirectory, MarkerFileName);
            if (!File.Exists(marker) || !ReleaseVersion.TryParse(File.ReadAllText(marker), out var version) || version <= current)
                return null;
            var staged = StagedPath(workDirectory);
            return File.Exists(Path.Combine(staged, UpdateArchive.EntryExecutable)) ? staged : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
