using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Crimson.Providers.Ea;

/// <summary>Raw machine values EADesktop's mode-4 identity reads. Collection is platform-specific.</summary>
public sealed record EaMachineInputs(
    string BaseboardManufacturer,
    string BaseboardSerial,
    string BiosManufacturer,
    string BiosSerial,
    uint SystemVolumeSerial,
    string VideoPnpDeviceId,
    string CpuVendor,
    uint CpuidLeaf1Edx,
    uint CpuidLeaf1Eax,
    string CpuBrand,
    string DiskSerial,
    IReadOnlyList<EaAdapterAddress> Adapters)
{
    public override string ToString() => "EA machine inputs";
}

public sealed record EaAdapterAddress(int InterfaceType, byte[] PhysicalAddress);

/// <summary>Reads <see cref="EaMachineInputs"/> from the running machine. Implementations never log the values.</summary>
public interface IEaMachineProbe
{
    Task<EaMachineInputs> CollectAsync(CancellationToken cancellationToken = default);
}

/// <summary>The derived values a <c>pc_sign</c> payload carries.</summary>
public sealed record EaMachineFields(string Mid, string DiskSerial, string Mac, int GpuDeviceId)
{
    public override string ToString() => "EA machine fields";
}

/// <summary>
/// EA's <c>pc_sign</c>: a base64url JSON payload describing the machine and an HMAC-SHA256 over that segment,
/// keyed with one of the client's embedded signing keys. Reproduces EADesktop 13.809's wire format byte for byte.
/// </summary>
public static partial class EaPcSign
{
    public const int KeyLength = 32;

    public static EaMachineFields DeriveFields(EaMachineInputs inputs)
    {
        var digest = Convert.ToHexStringLower(SHA1.HashData(BuildFingerprint(inputs)));
        var mac = FormatMac(SelectBestMac(inputs.Adapters));
        return new EaMachineFields(DeriveMid(digest, mac), Bounded(inputs.DiskSerial, 128), mac,
            GpuDeviceId(inputs.VideoPnpDeviceId));
    }

    /// <summary>The exact byte string EADesktop hashes for its legacy machine fingerprint.</summary>
    internal static byte[] BuildFingerprint(EaMachineInputs inputs)
    {
        var prefix = string.Join(";",
            Bounded(inputs.BaseboardManufacturer, 128),
            Bounded(inputs.BaseboardSerial, 128),
            Bounded(inputs.BiosManufacturer, 128),
            Bounded(inputs.BiosSerial, 64)) + ";";
        var bytes = new List<byte>(256);
        bytes.AddRange(EncodeLegacyUtf8(prefix));
        bytes.AddRange(Encoding.ASCII.GetBytes(inputs.SystemVolumeSerial.ToString("X8", CultureInfo.InvariantCulture)));
        bytes.Add((byte)';');
        bytes.AddRange(Encoding.UTF8.GetBytes(Bounded(inputs.VideoPnpDeviceId, 1024)));
        bytes.Add((byte)';');
        var cpu = $"{inputs.CpuVendor};{inputs.CpuidLeaf1Edx:X8}{inputs.CpuidLeaf1Eax:X8};{inputs.CpuBrand.TrimStart(' ')};";
        bytes.AddRange(cpu.Select(character => (byte)character)); // Latin-1
        return [.. bytes];
    }

    // EA copies WMI strings into fixed WCHAR buffers that keep one slot for the terminator.
    private static string Bounded(string? value, int capacity) =>
        value is null ? "" : value.Length < capacity ? value : value[..(capacity - 1)];

    /// <summary>EADesktop's converter encodes each UTF-16 unit on its own, without combining surrogate pairs.</summary>
    internal static byte[] EncodeLegacyUtf8(string value)
    {
        var output = new List<byte>(value.Length);
        foreach (var unit in value)
        {
            if (unit < 0x80) output.Add((byte)unit);
            else if (unit < 0x800) output.AddRange([(byte)(0xC0 | unit >> 6), (byte)(0x80 | unit & 0x3F)]);
            else output.AddRange([(byte)(0xE0 | unit >> 12), (byte)(0x80 | (unit >> 6) & 0x3F), (byte)(0x80 | unit & 0x3F)]);
        }
        return [.. output];
    }

    /// <summary>EA's three passes over the adapter list: a universal wired/Wi-Fi address, any wired/Wi-Fi, then anything.</summary>
    internal static byte[] SelectBestMac(IEnumerable<EaAdapterAddress> adapters)
    {
        var candidates = adapters.Where(adapter => adapter.PhysicalAddress.Length > 0).ToList();
        static bool WiredOrWifi(EaAdapterAddress adapter) => adapter.InterfaceType is 6 or 71;
        return (candidates.FirstOrDefault(item => WiredOrWifi(item) && (item.PhysicalAddress[0] & 0x02) == 0)
            ?? candidates.FirstOrDefault(WiredOrWifi)
            ?? candidates.FirstOrDefault())?.PhysicalAddress ?? [];
    }

    internal static string FormatMac(byte[] address) => "$" + Convert.ToHexStringLower(address);

    internal static string DeriveMid(string fingerprintSha1Hex, string normalizedMac) =>
        Fnv1a64(Encoding.ASCII.GetBytes(fingerprintSha1Hex + normalizedMac)).ToString(CultureInfo.InvariantCulture);

    internal static ulong Fnv1a64(ReadOnlySpan<byte> value)
    {
        var result = 0xCBF29CE484222325UL;
        foreach (var b in value) result = unchecked((result ^ b) * 0x100000001B3UL);
        return result;
    }

    internal static int GpuDeviceId(string videoPnpDeviceId) =>
        DeviceIdPattern().Match(videoPnpDeviceId) is { Success: true } match
            ? int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : 0;

    [GeneratedRegex("DEV_([0-9A-Fa-f]{4})")]
    private static partial Regex DeviceIdPattern();

    /// <summary>EA's unpadded local application-clock timestamp, e.g. <c>2026-1-5 9:3:7:42</c>.</summary>
    public static string FormatTimestamp(DateTime value) =>
        $"{value.Year}-{value.Month}-{value.Day} {value.Hour}:{value.Minute}:{value.Second}:{value.Millisecond}";

    /// <summary>
    /// The payload nlohmann::json serializes: keys in lexical order, no insignificant whitespace.
    /// <paramref name="signingVersion"/> is the 1-based index of the key that signs it.
    /// </summary>
    internal static string PayloadJson(EaMachineFields fields, string timestamp, int signingVersion)
    {
        if (signingVersion is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(signingVersion));
        var json = new StringBuilder(256);
        json.Append("{\"av\":\"v1\",\"bsn\":null,\"gid\":").Append(fields.GpuDeviceId.ToString(CultureInfo.InvariantCulture));
        json.Append(",\"hsn\":"); AppendString(json, fields.DiskSerial);
        json.Append(",\"mac\":"); AppendString(json, fields.Mac);
        json.Append(",\"mid\":"); AppendString(json, fields.Mid);
        json.Append(",\"msn\":null,\"sv\":"); AppendString(json, "v" + signingVersion.ToString(CultureInfo.InvariantCulture));
        json.Append(",\"ts\":"); AppendString(json, timestamp);
        return json.Append('}').ToString();
    }

    // Matches the reference serializer: only quotes, backslashes and control characters are escaped.
    private static void AppendString(StringBuilder json, string value)
    {
        json.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': json.Append("\\\""); break;
                case '\\': json.Append("\\\\"); break;
                case '\n': json.Append("\\n"); break;
                case '\r': json.Append("\\r"); break;
                case '\t': json.Append("\\t"); break;
                case '\b': json.Append("\\b"); break;
                case '\f': json.Append("\\f"); break;
                default:
                    if (character < 0x20) json.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else json.Append(character);
                    break;
            }
        }
        json.Append('"');
    }

    /// <summary>EA signs the ASCII base64url payload segment, not the JSON bytes.</summary>
    public static string Build(EaMachineFields fields, string timestamp, int signingVersion, byte[] signingKey)
    {
        if (signingKey.Length != KeyLength) throw new ArgumentException("EA pc_sign uses a 32-byte HMAC key.", nameof(signingKey));
        var body = Base64Url(Encoding.UTF8.GetBytes(PayloadJson(fields, timestamp, signingVersion)));
        var signature = HMACSHA256.HashData(signingKey, Encoding.ASCII.GetBytes(body));
        return body + "." + Base64Url(signature);
    }

    /// <summary>Signs with a randomly chosen production key, as the client does for each sign-in.</summary>
    public static string Build(EaMachineFields fields, EaClientSecrets secrets, DateTime now)
    {
        var index = RandomNumberGenerator.GetInt32(secrets.ProductionPcSignKeys.Count);
        return Build(fields, FormatTimestamp(now), index + 1, secrets.ProductionPcSignKeys[index]);
    }

    internal static string Base64Url(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
