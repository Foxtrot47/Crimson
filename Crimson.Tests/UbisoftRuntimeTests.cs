using System.Net;
using Crimson.Providers.Ubisoft;
using Crimson.Providers.Ubisoft.Protocol;

namespace Crimson.Tests;

public sealed class UbisoftRuntimeTests
{
    [Fact]
    public void OnlyAMissingAnswerFromUbisoftStartsAGameOffline()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.True(UbisoftRuntime.IsUnreachable(new HttpRequestException("no route"), default));
        Assert.True(UbisoftRuntime.IsUnreachable(new UbisoftDemuxException(UbisoftDemuxFailure.Closed, "closed"), default));
        Assert.True(UbisoftRuntime.IsUnreachable(new UbisoftDemuxException(UbisoftDemuxFailure.Timeout, "timeout"), default));
        Assert.True(UbisoftRuntime.IsUnreachable(new TaskCanceledException("HTTP timeout"), default));

        // Ubisoft answered: an HTTP status, a refused sign-in or the user's own cancellation is not offline.
        Assert.False(UbisoftRuntime.IsUnreachable(new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable), default));
        Assert.False(UbisoftRuntime.IsUnreachable(new UbisoftApiException(HttpStatusCode.Unauthorized), default));
        Assert.False(UbisoftRuntime.IsUnreachable(new UbisoftDemuxException(UbisoftDemuxFailure.Expired, "expired"), default));
        Assert.False(UbisoftRuntime.IsUnreachable(
            new UbisoftDemuxException(UbisoftDemuxFailure.Closed, "refused", authenticationFailed: true), default));
        Assert.False(UbisoftRuntime.IsUnreachable(new OperationCanceledException(cancelled.Token), cancelled.Token));
    }
}
