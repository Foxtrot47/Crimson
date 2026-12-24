using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaArchiveTests
{
    [Fact]
    public async Task Locale_selection_keeps_shared_and_unassigned_files_but_not_other_languages_or_patches()
    {
        await using var context = new EaTestContext();
        using var zip = new ZipArchive(new MemoryStream(context.Package));
        var manifest = EaManifest.Parse(EaTestContext.Manifest);
        var files = manifest.SelectFiles(zip, "fr-FR").Select(entry => entry.FullName).ToArray();
        Assert.Contains("unassigned.bin", files);
        Assert.Contains("game.exe", files);
        Assert.Contains("audio/fr/voice.bin", files);
        Assert.DoesNotContain("audio/en/voice.bin", files);
        Assert.DoesNotContain("patch.eapatch", files);
    }

    [Theory]
    [InlineData("en-GB", "en_GB")]
    [InlineData("zh-HK", "zh_TW")]
    [InlineData("de-DE", "en_US")]
    public void Locale_selection_normalizes_regions_before_falling_back(string requested, string expected)
    {
        var manifest = EaManifest.Parse(EaTestContext.Manifest.Replace("en_US,fr_FR", "en_US,en_GB,fr_FR,zh_CN,zh_TW"));
        Assert.Equal(expected, manifest.ResolveLocale(requested));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("folder/name:stream")]
    [InlineData("CON")]
    [InlineData("name.")]
    [InlineData("folder//name")]
    public void Unsafe_archive_paths_are_rejected(string path)
    {
        using var zip = new ZipArchive(new MemoryStream(EaTestContext.Zip(new Dictionary<string, byte[]> { [path] = [1] })));
        Assert.Throws<InvalidDataException>(() => EaManifest.Parse(EaTestContext.Manifest).SelectFiles(zip, "en_US"));
    }

    [Theory]
    [InlineData("GAME.EXE", "game.exe")]
    [InlineData("folder", "folder/child")]
    public void Windows_aliases_and_file_directory_conflicts_are_rejected(string first, string second)
    {
        using var zip = new ZipArchive(new MemoryStream(EaTestContext.Zip(new Dictionary<string, byte[]> { [first] = [1], [second] = [2] })));
        Assert.Throws<InvalidDataException>(() => EaManifest.Parse(EaTestContext.Manifest).SelectFiles(zip, "en_US"));
    }

    [Fact]
    public void Links_and_bad_file_crcs_are_rejected()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("link");
            entry.ExternalAttributes = unchecked((int)0xA0000000);
            using var file = entry.Open();
            file.Write([1, 2, 3]);
        }
        output.Position = 0;
        using var archive = new ZipArchive(output);
        Assert.Throws<InvalidDataException>(() => EaManifest.Parse(EaTestContext.Manifest).SelectFiles(archive, "en_US"));
        Assert.Throws<InvalidDataException>(() => EaArchive.CopyChecked(new MemoryStream([3, 2, 1]),
            Stream.Null, archive.Entries[0], CancellationToken.None));
    }

    [Fact]
    public async Task Expired_download_urls_are_renewed_but_full_body_and_wrong_range_responses_are_refused()
    {
        await using var context = new EaTestContext();
        var descriptor = new EaDownloadDescriptor(new Uri("https://download.dm.origin.com/old.zip"), context.Package.Length);
        var renewals = 0;
        context.CdnResponse = request => request.RequestUri!.AbsolutePath == "/old.zip"
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : EaTestContext.Range(request, context.Package);
        using (var stream = new EaRangeStream(context.Cdn, descriptor, _ =>
        {
            renewals++;
            return Task.FromResult(descriptor with { Uri = new Uri("https://download.dm.origin.com/new.zip") });
        }, CancellationToken.None))
        using (var archive = new EaArchive(stream, EaTestContext.Offer))
            Assert.Equal(EaLaunch.MohpaContentId, Assert.Single(archive.Manifest.ContentIds));
        Assert.Equal(1, renewals);

        context.CdnResponse = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(context.Package) };
        using var invalid = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => invalid.Read(new byte[1]));
    }

    [Fact]
    public async Task Dropped_and_stalled_range_requests_are_retried_then_reported_as_network_failures()
    {
        await using var context = new EaTestContext();
        var descriptor = new EaDownloadDescriptor(new Uri("https://download.dm.origin.com/test.zip"), context.Package.Length);
        var drops = 1;
        context.CdnResponse = request => Interlocked.Decrement(ref drops) >= 0
            ? throw new HttpRequestException("synthetic dropped connection")
            : EaTestContext.Range(request, context.Package);
        using (var stream = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), CancellationToken.None)
               { RetryDelay = TimeSpan.Zero })
        using (var archive = new EaArchive(stream, EaTestContext.Offer))
            Assert.Equal(EaLaunch.MohpaContentId, Assert.Single(archive.Manifest.ContentIds));
        Assert.Equal(2, context.RangeRequests);

        context.CdnResponse = request => Stalled(request, context.Package.Length);
        using var stalled = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), CancellationToken.None)
        { RequestTimeout = TimeSpan.FromMilliseconds(100), RetryDelay = TimeSpan.Zero };
        Assert.Throws<HttpRequestException>(() => stalled.Read(new byte[1]));
        Assert.Equal(5, context.RangeRequests);
    }

    [Fact]
    public async Task Caller_cancellation_during_a_range_read_is_not_reported_as_a_download_failure()
    {
        await using var context = new EaTestContext();
        var descriptor = new EaDownloadDescriptor(new Uri("https://download.dm.origin.com/test.zip"), context.Package.Length);
        using var cancellation = new CancellationTokenSource();
        context.CdnResponse = request =>
        {
            cancellation.Cancel();
            return Stalled(request, context.Package.Length);
        };
        using var stream = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), cancellation.Token)
        { RequestTimeout = Timeout.InfiniteTimeSpan, RetryDelay = TimeSpan.Zero };
        Assert.ThrowsAny<OperationCanceledException>(() => stream.Read(new byte[1]));
        Assert.Equal(1, context.RangeRequests);
    }

    private static HttpResponseMessage Stalled(HttpRequestMessage request, long length)
    {
        var range = Assert.Single(request.Headers.Range!.Ranges);
        var content = new StreamContent(new StallingStream());
        content.Headers.ContentRange = new ContentRangeHeaderValue(range.From!.Value, range.To!.Value, length);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    /// <summary>A response body whose bytes never arrive.</summary>
    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_package_cannot_supply_another_games_manifest()
    {
        await using var context = new EaTestContext();
        var descriptor = new EaDownloadDescriptor(new Uri("https://download.dm.origin.com/test.zip"), context.Package.Length);
        using var stream = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => new EaArchive(stream, EaTestContext.Offer with { ContentId = "different" }));
    }
}
