using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Crimson.Core;
using Crimson.Updates;
using Crimson.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;

namespace Crimson.Tests;

public sealed class UpdaterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"crimson-updater-{Guid.NewGuid():N}");
    private readonly ILogger _logger = new LoggerConfiguration().CreateLogger();

    public UpdaterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Theory]
    [InlineData("1.2.3", 1, 2, 3)]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("1.2.3+abc123", 1, 2, 3)]
    public void ParsesStableReleaseTags(string text, int major, int minor, int patch)
    {
        Assert.True(ReleaseVersion.TryParse(text, out var version));
        Assert.Equal(new ReleaseVersion(major, minor, patch), version);
    }

    [Theory]
    [InlineData("1.2")]
    [InlineData("1.2.3-beta.1")]
    [InlineData("1.2.3.4")]
    [InlineData("-1.2.3")]
    [InlineData("latest")]
    [InlineData("")]
    public void RejectsTagsThatAreNotStableReleases(string text) =>
        Assert.False(ReleaseVersion.TryParse(text, out _));

    [Theory]
    [InlineData("https://github.com/Foxtrot47/Crimson/releases/download/1.2.0/a.zip")]
    [InlineData("https://objects.githubusercontent.com/a")]
    public void GitHubOverHttpsIsTrusted(string url) => Assert.True(UpdateTrust.IsTrusted(new Uri(url)));

    [Theory]
    [InlineData("http://github.com/a.zip")]
    [InlineData("https://github.com.evil.example/a.zip")]
    [InlineData("https://evilgithubusercontent.com/a.zip")]
    [InlineData("https://github.com:8443/a.zip")]
    [InlineData("https://user:pass@github.com/a.zip")]
    [InlineData("http://127.0.0.1:8099/a.zip")]
    [InlineData("http://localhost/a.zip")]
    public void EverythingElseIsNotTrustedByDefault(string url) => Assert.False(UpdateTrust.IsTrusted(new Uri(url)));

    [Fact]
    public void OrdersVersionsNumericallyNotAsText()
    {
        Assert.True(new ReleaseVersion(1, 10, 0) > new ReleaseVersion(1, 9, 9));
        Assert.True(new ReleaseVersion(2, 0, 0) > new ReleaseVersion(1, 99, 99));
        Assert.False(new ReleaseVersion(1, 1, 0) > new ReleaseVersion(1, 1, 0));
    }

    [Fact]
    public void ReleaseWithPortableArchiveAndChecksumsIsOffered()
    {
        var release = GitHubReleaseSource.Parse(ReleaseJson(), "Foxtrot47/Crimson");

        Assert.NotNull(release);
        Assert.Equal(new ReleaseVersion(1, 2, 0), release.Version);
        Assert.Equal("Crimson-1.2.0-win-x64.zip", release.ArchiveName);
        Assert.Equal(1234, release.ArchiveSize);
        Assert.Equal("Notes", release.Notes);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("prerelease")]
    [InlineData("tag")]
    [InlineData("noarchive")]
    [InlineData("nochecksums")]
    [InlineData("archivehost")]
    [InlineData("checksumshost")]
    [InlineData("archivesize")]
    public void ReleaseThatCannotBeInstalledSafelyIsIgnored(string flaw) =>
        Assert.Null(GitHubReleaseSource.Parse(ReleaseJson(flaw), "Foxtrot47/Crimson"));

    [Fact]
    public void ReleaseNotesLoseTheirMarkdownMarkers()
    {
        var plain = GitHubReleaseSource.ToPlainText(
            "Intro with **bold** and `code`.\r\n\r\n\r\n### Group\r\n\r\n- first\r\n- second\r\n");

        Assert.Equal("Intro with bold and code.\n\nGroup\n\n• first\n• second", plain);
    }

    [Fact]
    public void ChecksumsAreMatchedByExactFileName()
    {
        var hash = new string('a', 64);
        var other = new string('b', 64);
        var text = $"{other}  Crimson-1.2.0-win-x64.msix\n{hash.ToUpperInvariant()} *Crimson-1.2.0-win-x64.zip\n";

        Assert.Equal(hash, UpdateArchive.FindChecksum(text, "Crimson-1.2.0-win-x64.zip"));
        Assert.Null(UpdateArchive.FindChecksum(text, "Crimson-1.2.0-win-x64.zi"));
        Assert.Null(UpdateArchive.FindChecksum("not-a-hash  Crimson-1.2.0-win-x64.zip", "Crimson-1.2.0-win-x64.zip"));
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("lib/../../evil.dll")]
    [InlineData("/etc/evil")]
    [InlineData("C:/evil.dll")]
    [InlineData("data.txt:stream")]
    [InlineData("lib//evil.dll")]
    public void ArchiveEntriesCannotLeaveTheStagingFolder(string name)
    {
        var archive = CreateZip(("Crimson.exe", Exe), (name, "x"));

        Assert.Throws<UpdateVerificationException>(() =>
            UpdateArchive.Extract(archive, Path.Combine(_root, "staged"), 1 << 20));
        Assert.False(File.Exists(Path.Combine(_root, "evil.dll")));
    }

    [Fact]
    public void ArchiveWithDuplicateNamesOrNoExecutableIsRejected()
    {
        var duplicate = CreateZip(("Crimson.exe", Exe), ("crimson.EXE", Exe));
        var missing = CreateZip(("lib/a.dll", "a"));

        Assert.Throws<UpdateVerificationException>(() => UpdateArchive.Extract(duplicate, Path.Combine(_root, "d"), 1 << 20));
        Assert.Throws<UpdateVerificationException>(() => UpdateArchive.Extract(missing, Path.Combine(_root, "m"), 1 << 20));
    }

    [Fact]
    public void ArchiveWhoseExecutableIsNotAWindowsProgramIsRejected()
    {
        var text = CreateZip(("Crimson.exe", "just text"));
        var dosOnly = CreateZip(("Crimson.exe", "MZ" + new string('x', 200)));

        Assert.Throws<UpdateVerificationException>(() => UpdateArchive.Extract(text, Path.Combine(_root, "text"), 1 << 20));
        Assert.Throws<UpdateVerificationException>(() => UpdateArchive.Extract(dosOnly, Path.Combine(_root, "dos"), 1 << 20));
    }

    [Fact]
    public void ArchiveThatExpandsPastTheLimitIsRejected()
    {
        var archive = CreateZip(("Crimson.exe", Exe + new string('x', 4096)));

        Assert.Throws<UpdateVerificationException>(() => UpdateArchive.Extract(archive, Path.Combine(_root, "big"), 1024));
    }

    [Fact]
    public void ArchiveExtractsNestedFiles()
    {
        var archive = CreateZip(("Crimson.exe", Exe), ("lib/native/a.dll", "dll"));
        var staged = Path.Combine(_root, "ok");

        UpdateArchive.Extract(archive, staged, 1 << 20);

        Assert.Equal("dll", File.ReadAllText(Path.Combine(staged, "lib", "native", "a.dll")));
    }

    [Fact]
    public async Task DownloadVerifiesTheChecksumAndStagesTheBuild()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe), ("lib/a.dll", "dll")));
        var release = Release(zip.Length);
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt")
            ? Text($"{Hex(zip)}  {release.ArchiveName}\n")
            : Bytes(zip));
        var progress = new List<double>();

        var staged = await new UpdateDownloader(new HttpClient(handler), _logger).PrepareAsync(
            release, Path.Combine(_root, "work"), new Progress<double>(progress.Add), CancellationToken.None);

        Assert.Equal(Exe, File.ReadAllText(Path.Combine(staged, "Crimson.exe")));
        Assert.Equal(1d, progress.Max(), 3);
    }

    [Fact]
    public async Task DownloadThatDoesNotMatchItsChecksumIsDiscarded()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length);
        var work = Path.Combine(_root, "work");
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt")
            ? Text($"{new string('0', 64)}  {release.ArchiveName}\n")
            : Bytes(zip));

        await Assert.ThrowsAsync<UpdateVerificationException>(() => new UpdateDownloader(new HttpClient(handler), _logger)
            .PrepareAsync(release, work, null, CancellationToken.None));

        Assert.Empty(Directory.GetFiles(work));
        Assert.False(Directory.Exists(Path.Combine(work, "staged")));
    }

    [Fact]
    public async Task DownloadRedirectedAwayFromGitHubIsRefused()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length);
        var handler = new FakeHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt")) return Text($"{Hex(zip)}  {release.ArchiveName}\n");
            var response = Bytes(zip);
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://evil.example/Crimson.zip");
            return response;
        });

        await Assert.ThrowsAsync<UpdateVerificationException>(() => new UpdateDownloader(new HttpClient(handler), _logger)
            .PrepareAsync(release, Path.Combine(_root, "work"), null, CancellationToken.None));
    }

    [Fact]
    public void ApplyReplacesFilesAddsNewOnesAndRemovesOnlyWhatAnEarlierUpdateInstalled()
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var staged = Directory.CreateDirectory(Path.Combine(_root, "staged")).FullName;
        Write(install, "Crimson.exe", "old");
        Write(install, "lib/old.dll", "old dll");
        Write(install, "user-notes.txt", "mine");
        File.WriteAllLines(Path.Combine(install, PortableUpdateApplier.ManifestFileName), ["Crimson.exe", "lib/old.dll"]);
        Write(staged, "Crimson.exe", "new");
        Write(staged, "lib/new.dll", "new dll");

        PortableUpdateApplier.Apply(staged, install);

        Assert.Equal("new", File.ReadAllText(Path.Combine(install, "Crimson.exe")));
        Assert.Equal("new dll", File.ReadAllText(Path.Combine(install, "lib", "new.dll")));
        Assert.False(File.Exists(Path.Combine(install, "lib", "old.dll")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(install, "user-notes.txt")));
        Assert.Equal(["Crimson.exe", "lib/new.dll"], File.ReadAllLines(Path.Combine(install, PortableUpdateApplier.ManifestFileName)));
        Assert.False(Directory.Exists(Path.Combine(install, PortableUpdateApplier.BackupDirectoryName)));
    }

    [Fact]
    public void ApplyFailurePartwayRestoresTheEarlierBuild()
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var staged = Directory.CreateDirectory(Path.Combine(_root, "staged")).FullName;
        Write(install, "a.txt", "old a");
        Write(install, "stale.dll", "stale");
        File.WriteAllLines(Path.Combine(install, PortableUpdateApplier.ManifestFileName), ["a.txt", "stale.dll"]);
        Write(staged, "a.txt", "new a");
        Write(staged, "z.txt", "new z");
        // A directory squatting on a destination makes the copy of z.txt fail after a.txt was replaced.
        Directory.CreateDirectory(Path.Combine(install, "z.txt"));

        Assert.ThrowsAny<Exception>(() => PortableUpdateApplier.Apply(staged, install));

        Assert.Equal("old a", File.ReadAllText(Path.Combine(install, "a.txt")));
        Assert.Equal("stale", File.ReadAllText(Path.Combine(install, "stale.dll")));
        Assert.Equal(["a.txt", "stale.dll"], File.ReadAllLines(Path.Combine(install, PortableUpdateApplier.ManifestFileName)));
    }

    [Fact]
    public void ApplyRefusesFoldersThatOverlap()
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(install, "staged")).FullName;
        Write(nested, "Crimson.exe", "new");

        Assert.Throws<ArgumentException>(() => PortableUpdateApplier.Apply(nested, install));
        Assert.Throws<ArgumentException>(() => PortableUpdateApplier.Apply(install, install));
        Assert.Throws<ArgumentException>(() => PortableUpdateApplier.Apply(install, nested));
    }

    [Fact]
    public void ApplyPutsBackFilesAnInterruptedUpdateLeftInTheBackupFolder()
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var staged = Directory.CreateDirectory(Path.Combine(_root, "staged")).FullName;
        Write(install, "partial.dll", "half-written");
        Write(install, $"{PortableUpdateApplier.BackupDirectoryName}/partial.dll", "original");
        Write(staged, "Crimson.exe", "new");

        PortableUpdateApplier.Apply(staged, install);

        Assert.Equal("original", File.ReadAllText(Path.Combine(install, "partial.dll")));
        Assert.False(Directory.Exists(Path.Combine(install, PortableUpdateApplier.BackupDirectoryName)));
    }

    [Fact]
    public void ApplyRefusesAnUpdateThatShipsTheBackupFolder()
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var staged = Directory.CreateDirectory(Path.Combine(_root, "staged")).FullName;
        Write(staged, "Crimson.exe", "new");
        Write(staged, $"{PortableUpdateApplier.BackupDirectoryName}/x.dll", "x");

        Assert.Throws<InvalidDataException>(() => PortableUpdateApplier.Apply(staged, install));
    }

    [Fact]
    public void ExtractionStopsWhenCancelled()
    {
        var archive = CreateZip(("Crimson.exe", Exe));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            UpdateArchive.Extract(archive, Path.Combine(_root, "cancelled"), 1 << 20, cancelled.Token));
    }

    [Fact]
    public async Task RedirectToAnotherHostIsRefusedBeforeAnythingIsSent()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length);
        var requested = new List<string>();
        var handler = new FakeHandler(request =>
        {
            requested.Add(request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath.EndsWith("SHA256SUMS.txt")) return Text($"{Hex(zip)}  {release.ArchiveName}\n");
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://evil.example/Crimson.zip");
            return redirect;
        });

        await Assert.ThrowsAsync<UpdateVerificationException>(() => new UpdateDownloader(new HttpClient(handler), _logger)
            .PrepareAsync(release, Path.Combine(_root, "work"), null, CancellationToken.None));

        Assert.DoesNotContain("evil.example", requested);
    }

    [Fact]
    public async Task RedirectToGitHubsAssetHostIsFollowed()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length);
        var handler = new FakeHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt")) return Text($"{Hex(zip)}  {release.ArchiveName}\n");
            if (request.RequestUri.Host == "github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://release-assets.githubusercontent.com/a/Crimson.zip");
                return redirect;
            }
            return Bytes(zip);
        });

        var staged = await new UpdateDownloader(new HttpClient(handler), _logger)
            .PrepareAsync(release, Path.Combine(_root, "work"), null, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(staged, "Crimson.exe")));
    }

    [Fact]
    public async Task UnpackedArchiveIsNotKeptNextToTheStagedBuild()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length);
        var work = Path.Combine(_root, "work");

        await new UpdateDownloader(new HttpClient(ServeRelease(zip, release)), _logger)
            .PrepareAsync(release, work, null, CancellationToken.None);

        Assert.Empty(Directory.GetFiles(work, "*.zip*"));
    }

    [Fact]
    public async Task TwoDownloadsStartedAtOnceFetchTheArchiveOnce()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length, new ReleaseVersion(1, 2, 0));
        var archiveRequests = 0;
        using var gate = new ManualResetEventSlim();
        var handler = new FakeHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt")) return Text($"{Hex(zip)}  {release.ArchiveName}\n");
            Interlocked.Increment(ref archiveRequests);
            gate.Wait(TimeSpan.FromSeconds(10));
            return Bytes(zip);
        });
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), release, handler: handler);
        await fixture.Service.CheckAsync();

        var first = Task.Run(fixture.Service.DownloadAsync);
        var second = Task.Run(fixture.Service.DownloadAsync);
        await Task.Delay(300);
        gate.Set();
        await Task.WhenAll(first, second);

        Assert.Equal(1, archiveRequests);
        Assert.Equal(UpdateState.ReadyToInstall, fixture.Service.State);
    }

    [Fact]
    public async Task InstallAndInstallOnExitRacingStartOneHelper()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length, new ReleaseVersion(1, 2, 0));
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), release, handler: ServeRelease(zip, release));
        await fixture.Service.CheckAsync(automatic: true);

        Parallel.Invoke(() => fixture.Service.Install(), () => fixture.Service.InstallOnExit(), () => fixture.Service.Install());

        Assert.Equal(1, fixture.Installer.LaunchCount);
    }

    [Fact]
    public async Task DownloadTimeoutIsAFailureNotACancellation()
    {
        var release = Release(10, new ReleaseVersion(1, 2, 0));
        var handler = new FakeHandler(_ => throw new TaskCanceledException("The request timed out."));
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), release, handler: handler);
        var failures = new List<UpdateFailure>();
        fixture.Service.DownloadFailed += failures.Add;

        await fixture.Service.CheckAsync(automatic: true);

        Assert.Equal([UpdateFailure.Download], failures);
        Assert.Equal(UpdateState.Failed, fixture.Service.State);
    }

    [Fact]
    public async Task AutomaticChecksHonorThePreferenceAndTheDailyLimit()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
        var fixture = CreateService(
            new ReleaseVersion(1, 1, 0), Release(10, new ReleaseVersion(1, 2, 0)), clock, UpdateSupport.FolderNotWritable);

        await fixture.Service.CheckAsync(automatic: true);
        await fixture.Service.CheckAsync(automatic: true);
        Assert.Equal(1, fixture.Source.Calls);
        Assert.Equal(UpdateState.Available, fixture.Service.State);

        clock.Advance(UpdateService.AutomaticCheckInterval + TimeSpan.FromMinutes(1));
        await fixture.Service.CheckAsync(automatic: true);
        Assert.Equal(2, fixture.Source.Calls);

        fixture.Settings.AutoCheckForUpdates = false;
        clock.Advance(TimeSpan.FromDays(3));
        await fixture.Service.CheckAsync(automatic: true);
        Assert.Equal(2, fixture.Source.Calls);

        await fixture.Service.CheckAsync();
        Assert.Equal(3, fixture.Source.Calls);
    }

    [Fact]
    public async Task OnlyAutomaticChecksAnnounceANewVersion()
    {
        var manual = CreateService(new ReleaseVersion(1, 1, 0), Release(10, new ReleaseVersion(1, 2, 0)));
        var announcedByManual = new List<UpdateRelease>();
        manual.Service.UpdateFound += announcedByManual.Add;
        await manual.Service.CheckAsync();
        Assert.Empty(announcedByManual);
        Assert.Equal(new ReleaseVersion(1, 2, 0), manual.Service.Available!.Version);

        var automatic = CreateService(
            new ReleaseVersion(1, 1, 0), Release(10, new ReleaseVersion(1, 2, 0)), support: UpdateSupport.FolderNotWritable);
        var announced = new List<UpdateRelease>();
        automatic.Service.UpdateFound += announced.Add;
        await automatic.Service.CheckAsync(automatic: true);
        Assert.Single(announced);
        Assert.Equal(UpdateState.Available, automatic.Service.State);
    }

    [Fact]
    public async Task AutomaticCheckDownloadsTheUpdateAndReportsEachStep()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length, new ReleaseVersion(1, 2, 0));
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), release, handler: ServeRelease(zip, release));
        var steps = new List<string>();
        fixture.Service.UpdateFound += _ => steps.Add("found");
        fixture.Service.DownloadStarted += r => steps.Add($"started {r.Version}");
        fixture.Service.DownloadCompleted += r => steps.Add($"completed {r.Version}");

        await fixture.Service.CheckAsync(automatic: true);

        Assert.Equal(["started 1.2.0", "completed 1.2.0"], steps);
        Assert.Equal(UpdateState.ReadyToInstall, fixture.Service.State);
        Assert.Null(fixture.Installer.LaunchedWith);
        Assert.NotNull(PendingUpdate.Find(fixture.WorkDirectory, new ReleaseVersion(1, 1, 0)));
    }

    [Fact]
    public async Task AutomaticDownloadFailureIsReportedAndLeavesNothingPending()
    {
        var release = Release(10, new ReleaseVersion(1, 2, 0));
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), release);
        var failures = new List<UpdateFailure>();
        fixture.Service.DownloadFailed += failures.Add;

        await fixture.Service.CheckAsync(automatic: true);

        Assert.Equal([UpdateFailure.Download], failures);
        Assert.Equal(UpdateState.Failed, fixture.Service.State);
        Assert.Null(PendingUpdate.Find(fixture.WorkDirectory, new ReleaseVersion(1, 1, 0)));
    }

    [Fact]
    public async Task DownloadedUpdateInstallsWithoutRestartWhenCrimsonExits()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length, new ReleaseVersion(1, 2, 0));
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), release, handler: ServeRelease(zip, release));
        await fixture.Service.CheckAsync(automatic: true);

        fixture.Service.InstallOnExit();

        Assert.False(fixture.Installer.Restart);
        Assert.NotNull(fixture.Installer.LaunchedWith);
    }

    [Fact]
    public async Task RestartToUpdateInstallsAndRestarts()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length, new ReleaseVersion(1, 2, 0));
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), release, handler: ServeRelease(zip, release));
        await fixture.Service.CheckAsync(automatic: true);

        Assert.True(fixture.Service.Install());

        Assert.True(fixture.Installer.Restart);
    }

    [Fact]
    public void ExitWithoutADownloadedUpdateStartsNoHelper()
    {
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), null);

        fixture.Service.InstallOnExit();

        Assert.Null(fixture.Installer.LaunchedWith);
    }

    [Theory]
    [InlineData("1.2.0", "1.1.0", true)]
    [InlineData("1.1.0", "1.1.0", false)]
    [InlineData("1.0.0", "1.1.0", false)]
    public void PendingUpdateIsOnlyOfferedWhenNewerThanTheRunningBuild(string staged, string running, bool expected)
    {
        var work = Path.Combine(_root, "work");
        Write(PendingUpdate.StagedPath(work), "Crimson.exe", "exe");
        PendingUpdate.MarkReady(work, Version(staged));

        Assert.Equal(expected, PendingUpdate.Find(work, Version(running)) is not null);
    }

    [Fact]
    public void PendingUpdateNeedsAStagedBuildAndItsMarker()
    {
        var work = Path.Combine(_root, "work");
        Write(PendingUpdate.StagedPath(work), "Crimson.exe", "exe");
        Assert.Null(PendingUpdate.Find(work, new ReleaseVersion(1, 0, 0)));

        PendingUpdate.MarkReady(work, new ReleaseVersion(1, 2, 0));
        Assert.NotNull(PendingUpdate.Find(work, new ReleaseVersion(1, 0, 0)));

        PendingUpdate.Clear(work);
        Assert.Null(PendingUpdate.Find(work, new ReleaseVersion(1, 0, 0)));
    }

    [Fact]
    public async Task FailedDownloadClearsTheMarkerOfAnEarlierUpdate()
    {
        var work = Path.Combine(_root, "work");
        Write(PendingUpdate.StagedPath(work), "Crimson.exe", "exe");
        PendingUpdate.MarkReady(work, new ReleaseVersion(1, 2, 0));
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length, new ReleaseVersion(1, 3, 0));
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt")
            ? Text($"{new string('0', 64)}  {release.ArchiveName}\n")
            : Bytes(zip));

        await Assert.ThrowsAsync<UpdateVerificationException>(() => new UpdateDownloader(new HttpClient(handler), _logger)
            .PrepareAsync(release, work, null, CancellationToken.None));

        Assert.Null(PendingUpdate.Find(work, new ReleaseVersion(1, 0, 0)));
    }

    [Fact]
    public async Task ManualCheckCountsTowardTheDailyLimit()
    {
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), Release(10, new ReleaseVersion(1, 2, 0)));

        await fixture.Service.CheckAsync();
        await fixture.Service.CheckAsync(automatic: true);

        Assert.Equal(1, fixture.Source.Calls);
    }

    [Fact]
    public async Task SameOrOlderReleaseIsUpToDate()
    {
        var fixture = CreateService(new ReleaseVersion(1, 2, 0), Release(10, new ReleaseVersion(1, 2, 0)));

        await fixture.Service.CheckAsync();

        Assert.Equal(UpdateState.UpToDate, fixture.Service.State);
        Assert.Null(fixture.Service.Available);
    }

    [Fact]
    public async Task PackagedBuildsLeaveUpdatingToWindows()
    {
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), Release(10, new ReleaseVersion(1, 2, 0)), support: UpdateSupport.Packaged);

        await fixture.Service.CheckAsync();

        Assert.Equal(0, fixture.Source.Calls);
        Assert.Equal(UpdateState.Idle, fixture.Service.State);
    }

    [Fact]
    public async Task AutomaticCheckFailureIsSilentButAManualOneIsReported()
    {
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), null, throwOnCheck: true);

        await fixture.Service.CheckAsync(automatic: true);
        Assert.Equal(UpdateState.Idle, fixture.Service.State);

        await fixture.Service.CheckAsync();
        Assert.Equal(UpdateState.Failed, fixture.Service.State);
        Assert.Equal(UpdateFailure.Check, fixture.Service.Failure);
    }

    [Fact]
    public async Task DownloadedUpdateIsHandedToTheInstaller()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length, new ReleaseVersion(1, 2, 0));
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), release, handler: new FakeHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt") ? Text($"{Hex(zip)}  {release.ArchiveName}\n") : Bytes(zip)));

        await fixture.Service.CheckAsync();
        await fixture.Service.DownloadAsync();

        Assert.Equal(UpdateState.ReadyToInstall, fixture.Service.State);
        Assert.True(fixture.Service.Install());
        Assert.True(fixture.Installer.Restart);
        Assert.True(File.Exists(Path.Combine(fixture.Installer.LaunchedWith!, "Crimson.exe")));
    }

    [Fact]
    public async Task FailedVerificationLeavesNothingToInstall()
    {
        var zip = File.ReadAllBytes(CreateZip(("Crimson.exe", Exe)));
        var release = Release(zip.Length, new ReleaseVersion(1, 2, 0));
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), release, handler: new FakeHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt") ? Text($"{new string('f', 64)}  {release.ArchiveName}\n") : Bytes(zip)));

        await fixture.Service.CheckAsync();
        await fixture.Service.DownloadAsync();

        Assert.Equal(UpdateState.Failed, fixture.Service.State);
        Assert.Equal(UpdateFailure.Verification, fixture.Service.Failure);
        Assert.False(fixture.Service.Install());
        Assert.Null(fixture.Installer.LaunchedWith);
    }

    [Fact]
    public void InstallFailureRecordedByTheHelperIsReportedOnce()
    {
        var fixture = CreateService(new ReleaseVersion(1, 1, 0), null);
        File.WriteAllText(fixture.FailureMarker, "Access denied");

        Assert.Equal("Access denied", fixture.Service.TakeInstallFailure());
        Assert.Null(fixture.Service.TakeInstallFailure());
    }

    private sealed record ServiceFixture(
        UpdateService Service, FakeSource Source, FakeInstaller Installer, SettingsManager Settings, string FailureMarker,
        string WorkDirectory);

    private ServiceFixture CreateService(
        ReleaseVersion current,
        UpdateRelease? latest,
        TimeProvider? clock = null,
        UpdateSupport support = UpdateSupport.Supported,
        bool throwOnCheck = false,
        HttpMessageHandler? handler = null)
    {
        var data = Path.Combine(_root, "data-" + Guid.NewGuid().ToString("N"));
        var settings = new SettingsManager(
            new Storage(_logger, data, _root), NullLogger<SettingsManager>.Instance, _root, Path.Combine(data, "logs"));
        var source = new FakeSource(latest, throwOnCheck);
        var installer = new FakeInstaller(support);
        var marker = Path.Combine(data, "update-failure.txt");
        var service = new UpdateService(
            source,
            new UpdateDownloader(new HttpClient(handler ?? new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), _logger),
            installer, settings, new TestUiDispatcher(), _logger, current, Path.Combine(data, "updates"), marker, clock);
        return new ServiceFixture(service, source, installer, settings, marker, Path.Combine(data, "updates"));
    }

    private static UpdateRelease Release(long size, ReleaseVersion? version = null)
    {
        var v = version ?? new ReleaseVersion(1, 2, 0);
        return new UpdateRelease(
            v, "Notes", new Uri($"https://github.com/Foxtrot47/Crimson/releases/tag/{v}"),
            GitHubReleaseSource.ArchiveNameFor(v),
            new Uri($"https://github.com/Foxtrot47/Crimson/releases/download/{v}/{GitHubReleaseSource.ArchiveNameFor(v)}"),
            size,
            new Uri($"https://github.com/Foxtrot47/Crimson/releases/download/{v}/SHA256SUMS.txt"));
    }

    private static byte[] ReleaseJson(string? flaw = null)
    {
        var archiveHost = flaw == "archivehost" ? "evil.example" : "github.com";
        var checksumsHost = flaw == "checksumshost" ? "evil.example" : "github.com";
        var assets = new List<object>();
        if (flaw != "noarchive")
            assets.Add(new
            {
                name = "Crimson-1.2.0-win-x64.zip",
                size = flaw == "archivesize" ? 0 : 1234,
                browser_download_url = $"https://{archiveHost}/Foxtrot47/Crimson/releases/download/1.2.0/Crimson-1.2.0-win-x64.zip"
            });
        if (flaw != "nochecksums")
            assets.Add(new
            {
                name = "SHA256SUMS.txt",
                size = 200,
                browser_download_url = $"https://{checksumsHost}/Foxtrot47/Crimson/releases/download/1.2.0/SHA256SUMS.txt"
            });
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            tag_name = flaw == "tag" ? "latest" : "1.2.0",
            html_url = "https://github.com/Foxtrot47/Crimson/releases/tag/1.2.0",
            body = "Notes",
            draft = flaw == "draft",
            prerelease = flaw == "prerelease",
            assets
        });
    }

    private string CreateZip(params (string Name, string Content)[] entries)
    {
        var path = Path.Combine(_root, $"archive-{Guid.NewGuid():N}.zip");
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
        return path;
    }

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Content that passes the "is a Windows program" check.</summary>
    private static readonly string Exe = "MZ" + new string('\0', 58) + "@\0\0\0" + "PE\0\0 test executable";

    private static ReleaseVersion Version(string text)
    {
        Assert.True(ReleaseVersion.TryParse(text, out var version));
        return version;
    }

    private static FakeHandler ServeRelease(byte[] zip, UpdateRelease release) => new(request =>
        request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt") ? Text($"{Hex(zip)}  {release.ArchiveName}\n") : Bytes(zip));

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private sealed class FakeSource(UpdateRelease? latest, bool fail) : IUpdateSource
    {
        public int Calls { get; private set; }

        public Task<UpdateRelease?> GetLatestAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return fail ? throw new HttpRequestException("offline") : Task.FromResult(latest);
        }
    }

    private sealed class FakeInstaller(UpdateSupport support) : IUpdateInstaller
    {
        public UpdateSupport Support { get; } = support;
        public string? LaunchedWith { get; private set; }
        public bool Restart { get; private set; }
        private int _launchCount;
        public int LaunchCount => _launchCount;

        public void Launch(string stagedDirectory, bool restart)
        {
            Interlocked.Increment(ref _launchCount);
            LaunchedWith = stagedDirectory;
            Restart = restart;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
