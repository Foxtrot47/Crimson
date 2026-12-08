using System;

namespace Crimson.Updates;

/// <summary>A published portable build and the assets needed to download and verify it.</summary>
public sealed record UpdateRelease(
    ReleaseVersion Version,
    string Notes,
    Uri PageUrl,
    string ArchiveName,
    Uri ArchiveUrl,
    long ArchiveSize,
    Uri ChecksumsUrl);

public enum UpdateSupport
{
    Supported,
    /// <summary>The package manager (Microsoft Store or MSIX) delivers updates.</summary>
    Packaged,
    /// <summary>The install folder cannot be written, so files cannot be replaced without elevation.</summary>
    FolderNotWritable
}

public enum UpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    ReadyToInstall,
    Installing,
    Failed
}

public enum UpdateFailure
{
    None,
    Check,
    Download,
    Verification,
    Install
}

/// <summary>The downloaded or extracted update failed an integrity or safety check.</summary>
public sealed class UpdateVerificationException : Exception
{
    public UpdateVerificationException(string message) : base(message) { }
}

/// <summary>Platform half of an update: where files are replaced and how the replacement is started.</summary>
public interface IUpdateInstaller
{
    UpdateSupport Support { get; }

    /// <summary>
    /// Starts the helper that waits for this process to exit and replaces the install folder from
    /// <paramref name="stagedDirectory"/>. With <paramref name="restart"/> it then starts the new build.
    /// The caller must exit afterwards.
    /// </summary>
    void Launch(string stagedDirectory, bool restart);
}

public interface IUpdateSource
{
    /// <summary>The newest stable release, or null when none is published or it offers no portable build.</summary>
    System.Threading.Tasks.Task<UpdateRelease?> GetLatestAsync(System.Threading.CancellationToken cancellationToken);
}
