using System.Security.Cryptography;
using System.Text;
using Crimson.Providers.Ea;

namespace Crimson.Tests.Ea;

public sealed class EaBundledClientTests
{
    [Fact]
    public async Task Bundled_application_credentials_start_sign_in_without_local_bootstrap_or_EA_files()
    {
        using var http = new HttpClient();
        var auth = new EaAuthentication(new EaApi(http), new UnusedSessionStore(), EaBundledClient.Load(), new Machine());

        var attempt = await auth.BeginSignInAsync();

        var parameters = attempt.Uri.Query[1..].Split('&')
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
        var signed = parameters["pc_sign"].Split('.');
        var expected = HMACSHA256.HashData(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray(),
            Encoding.ASCII.GetBytes(signed[0]));
        Assert.Equal(Convert.ToBase64String(expected).TrimEnd('=').Replace('+', '-').Replace('/', '_'), signed[1]);
        Assert.Equal("S256", parameters["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(parameters["state"]));
    }

    private sealed class UnusedSessionStore : IEaSessionStore
    {
        public Task<EaSession?> LoadAsync(CancellationToken ct) => throw new InvalidOperationException("Sign-in must not require existing account or bootstrap files.");
        public Task SaveAsync(EaSession session, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync() => throw new NotSupportedException();
    }
    private sealed class Machine : IEaMachineProbe
    {
        public Task<EaMachineInputs> CollectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EaMachineInputs("board", "serial", "bios", "serial", 1, "", "GenuineIntel", 1, 1, "CPU", "disk", []));
    }
}
