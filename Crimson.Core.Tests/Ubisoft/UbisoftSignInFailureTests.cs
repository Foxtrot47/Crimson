using System.Net;
using Crimson.Providers.Ubisoft;
using Crimson.Resources;

namespace Crimson.Core.Tests.Ubisoft;

public sealed class UbisoftSignInFailureTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false, nameof(UiStrings.UbisoftInvalidCredentials))]
    [InlineData(HttpStatusCode.BadRequest, true, nameof(UiStrings.UbisoftInvalidCode))]
    [InlineData(HttpStatusCode.Forbidden, false, nameof(UiStrings.UbisoftSignInBlocked))]
    [InlineData(HttpStatusCode.TooManyRequests, true, nameof(UiStrings.UbisoftSignInBlocked))]
    [InlineData(HttpStatusCode.InternalServerError, false, nameof(UiStrings.UbisoftSignInUnavailable))]
    public void ServerAnswersBecomeAdviceForTheCurrentStep(HttpStatusCode status, bool codeStep, string expected) =>
        Assert.Equal(typeof(UiStrings).GetProperty(expected)!.GetValue(null),
            UbisoftSignInFailure.Describe(new UbisoftApiException(status), codeStep));

    [Fact]
    public void NetworkFailuresAskToCheckTheConnection()
    {
        Assert.Equal(UiStrings.UbisoftSignInUnavailable, UbisoftSignInFailure.Describe(new HttpRequestException("dns"), false));
        Assert.Equal(UiStrings.UbisoftSignInUnavailable, UbisoftSignInFailure.Describe(new TaskCanceledException(), true));
    }
}
