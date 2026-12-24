using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;

namespace Crimson.Providers.Ea;

public interface IEaLicenseMachine
{
    Task<string> GetLicenseMachineHash(string contentId, CancellationToken ct);
}

public sealed record EaSignedLicense(string ContentId, byte[] Body, byte[] Signature)
{
    internal const int MaximumBodyBytes = 65536;
    internal const int MaximumDlfBytes = 65 + MaximumBodyBytes;
    public override string ToString() => "EA signed license";
    public byte[] ToDlf()
    {
        if (Body.Length is 0 or > MaximumBodyBytes || Signature.Length is 0 or > 64)
            throw new InvalidDataException("Invalid EA license length.");
        var result = new byte[65 + Body.Length];
        Signature.CopyTo(result, 0);
        Body.CopyTo(result, 65);
        return result;
    }
}

public sealed class EaLicenseService(HttpClient http, IEaLicenseMachine machine, ICredentialProtector protector, string providerRoot)
{
    public async Task Install(EaSession session, EaOffer offer, string licenseRoot, CancellationToken ct)
    {
        if (!EaLaunch.Supports(offer.ContentId)) throw new InvalidDataException("This game's EA license binding is not supported.");
        var hash = await machine.GetLicenseMachineHash(offer.ContentId, ct);
        var signed = await Fetch(session, offer.ContentId, hash, ct);
        await Save(signed, licenseRoot, ct);
    }
    internal async Task<EaSignedLicense> Fetch(EaSession session, string contentId, string machineHash, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://gateway.ea.com/proxy/access/licenses?contentId=" + Uri.EscapeDataString(contentId) +
            "&machineHash=" + Uri.EscapeDataString(machineHash) + "&userId=" + Uri.EscapeDataString(session.Identity.UserId));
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
    private async Task Save(EaSignedLicense signed, string licenseRoot, CancellationToken ct)
    {
        var root = EaPaths.Root(licenseRoot);
        var path = EaPaths.Resolve(root, signed.ContentId + ".dlf");
        if (File.Exists(path))
        {
            // The shared license folder is writable by other software; never back up more than a license can hold.
            if (new FileInfo(path).Length > EaSignedLicense.MaximumDlfBytes)
                throw new InvalidDataException("The existing EA license file is too large.");
            var previous = await File.ReadAllBytesAsync(path, ct);
            var backup = Path.Combine(providerRoot, "license-backups", signed.ContentId + "-" +
                Convert.ToHexStringLower(SHA256.HashData(previous)) + ".dat");
            if (!File.Exists(backup)) await EaFile.WriteAtomic(backup, protector.Protect(Convert.ToBase64String(previous)), ct);
        }
        await EaFile.WriteAtomic(path, signed.ToDlf(), ct);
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
