using System;
using System.IO;

namespace Crimson.Providers.Ea;

internal static class EaBundledClient
{
    internal static EaClientSecrets Load()
    {
        using var stream = typeof(EaBundledClient).Assembly.GetManifestResourceStream("Crimson.Ea.ClientCredentials.json")
            ?? throw new InvalidOperationException("This Crimson build is missing its EA application credentials.");
        using var reader = new StreamReader(stream);
        return EaClientSecrets.FromPrivateJson(reader.ReadToEnd());
    }
}
