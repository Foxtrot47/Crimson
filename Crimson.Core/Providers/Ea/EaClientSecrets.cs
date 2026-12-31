using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Crimson.Providers.Ea;

/// <summary>
/// Application credentials the EA desktop client embeds: the OAuth client secret and the HMAC keys that sign
/// <c>pc_sign</c>. Crimson loads these from a build-provisioned resource, not an installed EA client.
/// Never log these values or commit credential material to source control.
/// </summary>
public sealed class EaClientSecrets
{
    public required IReadOnlyList<byte[]> ProductionPcSignKeys { get; init; }
    public required string ClientSecret { get; init; }

    /// <summary>Reads the game token inside EA's signed licenses. Optional: only titles that exchange an SDK ticket need it.</summary>
    public byte[]? LicenseKey { get; init; }

    public override string ToString() => "EA application credentials";

    internal static EaClientSecrets FromPrivateJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetInt32() != 1) throw new FormatException("Unsupported EA secret-store schema.");
        var keys = root.GetProperty("productionPcSignKeys").EnumerateArray().Select(value => value.GetBytesFromBase64()).ToArray();
        if (keys.Length == 0 || keys.Any(key => key.Length != EaPcSign.KeyLength))
            throw new FormatException("EA secret store holds an invalid signing key.");
        var secret = root.GetProperty("clientSecret").GetString();
        if (string.IsNullOrEmpty(secret)) throw new FormatException("EA secret store has no client secret.");
        var licenseKey = root.TryGetProperty("licenseKey", out var value) ? value.GetBytesFromBase64() : null;
        if (licenseKey is not (null or { Length: 16 })) throw new FormatException("EA secret store holds an invalid license key.");
        return new EaClientSecrets
        {
            ProductionPcSignKeys = keys,
            ClientSecret = secret,
            LicenseKey = licenseKey,
        };
    }
}
