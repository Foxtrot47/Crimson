using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace Crimson.Updates;

/// <summary>Downloads a release archive, checks it against the published SHA-256 and unpacks it for installation.</summary>
public sealed class UpdateDownloader
{
    public const long MaxArchiveBytes = 1L << 30;
    public const long MaxExtractedBytes = 3L << 30;
    private const int MaxChecksumBytes = 64 * 1024;

    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public UpdateDownloader(HttpClient http, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(logger);
        _http = http;
        _logger = logger;
    }

    /// <summary>Downloads and verifies <paramref name="release"/> under <paramref name="workDirectory"/>; returns the folder holding the unpacked build.</summary>
    public async Task<string> PrepareAsync(
        UpdateRelease release,
        string workDirectory,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentException.ThrowIfNullOrWhiteSpace(workDirectory);
        if (release.ArchiveSize <= 0 || release.ArchiveSize > MaxArchiveBytes)
            throw new UpdateVerificationException("The release archive has an unexpected size.");
        if (!UpdateTrust.IsTrusted(release.ArchiveUrl) || !UpdateTrust.IsTrusted(release.ChecksumsUrl))
            throw new UpdateVerificationException("The release assets are not hosted by GitHub.");

        Directory.CreateDirectory(workDirectory);
        PendingUpdate.Clear(workDirectory);
        var expected = await FetchExpectedChecksumAsync(release, cancellationToken).ConfigureAwait(false);
        var archivePath = Path.Combine(workDirectory, release.ArchiveName);
        await DownloadArchiveAsync(release, expected, archivePath, progress, cancellationToken).ConfigureAwait(false);

        var staged = PendingUpdate.StagedPath(workDirectory);
        if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true);
        try
        {
            await Task.Run(() => UpdateArchive.Extract(archivePath, staged, MaxExtractedBytes, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            PendingUpdate.MarkReady(workDirectory, release.Version);
        }
        catch
        {
            TryDelete(staged);
            throw;
        }
        finally
        {
            // The unpacked build is what gets installed; the archive would only waste disk.
            try { File.Delete(archivePath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        _logger.Information("Prepared update {Version} in {Directory}", release.Version, staged);
        return staged;
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private async Task<string> FetchExpectedChecksumAsync(UpdateRelease release, CancellationToken cancellationToken)
    {
        using var response = await GetAsync(release.ChecksumsUrl, cancellationToken).ConfigureAwait(false);
        var bytes = await UpdateHttp.ReadBoundedAsync(response.Content, MaxChecksumBytes, cancellationToken).ConfigureAwait(false);
        return UpdateArchive.FindChecksum(Encoding.UTF8.GetString(bytes), release.ArchiveName)
            ?? throw new UpdateVerificationException($"{GitHubReleaseSource.ChecksumsAssetName} does not list {release.ArchiveName}.");
    }

    private async Task DownloadArchiveAsync(
        UpdateRelease release,
        string expectedHash,
        string archivePath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var partial = archivePath + ".partial";
        try
        {
            using var response = await GetAsync(release.ArchiveUrl, cancellationToken).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is { } declared && declared != release.ArchiveSize)
                throw new UpdateVerificationException("The download size does not match the release.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    received += read;
                    if (received > release.ArchiveSize)
                        throw new UpdateVerificationException("The download is larger than the release.");
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    progress?.Report((double)received / release.ArchiveSize);
                }
            }

            if (received != release.ArchiveSize)
                throw new UpdateVerificationException("The download ended early.");
            var actual = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new UpdateVerificationException("The download does not match its published checksum.");
            File.Move(partial, archivePath, overwrite: true);
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken cancellationToken)
    {
        var response = await UpdateHttp.GetTrustedAsync(_http, url, accept: null, cancellationToken).ConfigureAwait(false);
        try
        {
            response.EnsureSuccessStatusCode();
            // Backstop for a handler that follows redirects itself: the final address must still be GitHub.
            if (!UpdateTrust.IsTrusted(response.RequestMessage?.RequestUri))
                throw new UpdateVerificationException("The download was redirected away from GitHub.");
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
