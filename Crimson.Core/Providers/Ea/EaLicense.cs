using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Crimson.Core;

namespace Crimson.Providers.Ea;

public interface IEaLicenseMachine
{
    Task<string> GetLicenseMachineHashAsync(EaTitle title, CancellationToken ct);
}

public sealed record EaSignedLicense(string ContentId, byte[] Body, byte[] Signature)
{
    internal const int MaximumBodyBytes = 65536;
    internal const int MaximumDlfBytes = 65 + MaximumBodyBytes;
    public override string ToString() => "EA signed license";
    public byte[] ToDlf(EaMachineBinding binding)
    {
        // Access DRM reads at most 64 characters of Base64 up to a zero byte; later libraries read a fixed 64-byte slot.
        var accessDrm = binding == EaMachineBinding.AccessDrm;
        if (Body.Length is 0 or > MaximumBodyBytes || Signature.Length == 0 || Signature.Length > (accessDrm ? 48 : 64))
            throw new InvalidDataException("Invalid EA license length.");
        var signature = accessDrm ? Encoding.ASCII.GetBytes(Convert.ToBase64String(Signature)) : Signature;
        var start = (accessDrm ? signature.Length : 64) + 1;
        var result = new byte[start + Body.Length];
        signature.CopyTo(result, 0);
        Body.CopyTo(result, start);
        return result;
    }
}

/// <param name="licenseKey">Needed only by <see cref="ExchangeAsync"/>.</param>
public sealed class EaLicenseService(HttpClient http, IEaLicenseMachine machine, ICredentialProtector protector, string providerRoot,
    byte[]? licenseKey = null)
{
    public async Task InstallAsync(EaSession session, EaTitle title, string licenseRoot, CancellationToken ct)
    {
        var hash = await machine.GetLicenseMachineHashAsync(title, ct);
        await SaveAsync(await FetchAsync(session, title.ContentId, hash, null, ct), title.MachineBinding, licenseRoot, ct);
    }

    /// <summary>Trades the game's SDK ticket for a license from EA, installs it and returns the game token EA put inside.</summary>
    public async Task<string> ExchangeAsync(EaSession session, EaTitle title, string ticket, string licenseRoot, CancellationToken ct)
    {
        var hash = await machine.GetLicenseMachineHashAsync(title, ct);
        var signed = await FetchAsync(session, title.ContentId, hash, ticket, ct);
        var token = ReadGameToken(signed, session.Identity.UserId, hash, licenseKey ??
            throw new InvalidDataException("This build has no EA license key."));
        await SaveAsync(signed, title.MachineBinding, licenseRoot, ct);
        return token;
    }

    /// <summary>Reads the token from a license whose signature was verified, and only if it was issued for exactly this request.</summary>
    internal static string ReadGameToken(EaSignedLicense signed, string userId, string machineHash, byte[] key)
    {
        XElement[] fields;
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            var plain = aes.DecryptCbc(signed.Body, new byte[16]);
            using var reader = XmlReader.Create(new MemoryStream(plain),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            fields = XElement.Load(reader).DescendantsAndSelf().ToArray();
        }
        catch (Exception error) when (error is CryptographicException or XmlException)
        {
            throw new InvalidDataException("The EA license could not be read.");
        }
        string? Field(string name) => fields.Where(field => field.Name.LocalName == name).ToArray() is [var only] ? only.Value : null;
        if (Field("ContentId") != signed.ContentId || Field("UserId") != userId || Field("MachineHash") != machineHash)
            throw new InvalidDataException("The EA license was issued for something else.");
        return Field("GameToken") is { Length: > 0 } token ? token : throw new InvalidDataException("The EA license has no game token.");
    }

    internal async Task<EaSignedLicense> FetchAsync(EaSession session, string contentId, string machineHash, string? ticket, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://gateway.ea.com/proxy/access/licenses?contentId=" + Uri.EscapeDataString(contentId) +
            "&machineHash=" + Uri.EscapeDataString(machineHash) + "&userId=" + Uri.EscapeDataString(session.Identity.UserId) +
            (ticket is null ? "" : "&requestToken=" + Uri.EscapeDataString(ticket)));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Tokens.AccessToken);
        request.Headers.TryAddWithoutValidation("User-Agent", "OOA/5.02.21");
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException) { throw new HttpRequestException("The EA license service could not be reached."); }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new EaApiException(response.StatusCode, response.StatusCode == System.Net.HttpStatusCode.Unauthorized);
            var signature = ReadSignature(response);
            await response.Content.LoadIntoBufferAsync(EaSignedLicense.MaximumBodyBytes, ct);
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            if (!Verify(body, signature)) throw new InvalidDataException("The EA license signature did not verify.");
            return new EaSignedLicense(contentId, body, signature);
        }
    }
    private static byte[] ReadSignature(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("X-Signature", out var signatures) ||
            signatures.SingleOrDefault() is not { Length: > 0 and <= 128 } signature)
            throw new InvalidDataException("The EA license response has no signature.");
        try { return Convert.FromBase64String(signature); }
        catch (FormatException) { throw new InvalidDataException("The EA license signature is malformed."); }
    }
    private async Task SaveAsync(EaSignedLicense signed, EaMachineBinding binding, string licenseRoot, CancellationToken ct)
    {
        var root = EaPaths.Root(licenseRoot);
        var path = EaPaths.Resolve(root, signed.ContentId + ".dlf");
        if (File.Exists(path))
        {
            // The shared license folder is writable by other software; never back up more than a license can hold.
            await using var existing = File.OpenRead(path);
            if (existing.Length > EaSignedLicense.MaximumDlfBytes)
                throw new InvalidDataException("The existing EA license file is too large.");
            var previous = new byte[existing.Length];
            await existing.ReadExactlyAsync(previous, ct);
            var backup = Path.Combine(providerRoot, "license-backups", signed.ContentId + "-" +
                Convert.ToHexStringLower(SHA256.HashData(previous)) + ".dat");
            if (!File.Exists(backup)) await EaFile.WriteAtomicAsync(backup, protector.Protect(Convert.ToBase64String(previous)), ct);
        }
        await EaFile.WriteAtomicAsync(path, signed.ToDlf(binding), ct);
    }

    // Public verification parameters, not license/signing secrets (EA Desktop 13.809).
    private static readonly DSAParameters s_publicKey = new()
    {
        P = Convert.FromHexString("fd7f53811d75122952df4a9c2eece4e7f611b7523cef4400c31e3f80b6512669455d402251fb593d8d58fabfc5f5ba30f6cb9b556cd7813b801d346ff26660b76b9950a5a49f9fe8047b1022c24fbba9d7feb7c61bf83b57e7c6a8a6150f04fb83f6d3c51ec3023554135a169132f675f3ae2b61d72aeff22203199dd14801c7"),
        Q = Convert.FromHexString("9760508f15230bccb292b982a2eb840bf0581cf5"),
        G = Convert.FromHexString("f7e1a085d69b3ddecbbcab5c36b857b97994afbbfa3aea82f9574c0b3d0782675159578ebad4594fe67107108180b449167123e84c281613b7cf09328cc8a6e13c167a8b547c8d28e0a3ae1e2bb3a675916ea37f0bfa213562f1fb627a01243bcca4f1bea8519089a883dfe15ae59f06928b665e807b552564014c3bfecf492a"),
        Y = Convert.FromHexString("6d9d6f88e76845817f3c894cd17695d2e0898a433e78948afdbbf7e604d800e25e7f64cfc3149328f0bda285dffaafbcba6c5e462a0e5e25d2a8aa9b3f9f7bb84fa09092347d71f162f8910428cbdbd36f62f107cb916f1530ef8e066b62fd04570c46a96b125fd272ac28d05bd82652b3f43ffb6e311396d4f5b87fda0aa299")
    };
    internal static bool Verify(byte[] body, byte[] signature, DSAParameters? publicKey = null)
    {
        if (body.Length is 0 or > EaSignedLicense.MaximumBodyBytes || signature.Length is 0 or > 64) return false;
        try
        {
            using var dsa = DSA.Create();
            dsa.ImportParameters(publicKey ?? s_publicKey);
            return dsa.VerifyData(body, signature, HashAlgorithmName.SHA1, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException) { return false; }
    }
}
