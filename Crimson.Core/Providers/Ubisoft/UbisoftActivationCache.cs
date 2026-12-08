using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using Crimson.Core;

namespace Crimson.Providers.Ubisoft;

/// <summary>
/// The last Denuvo game token Ubisoft issued per account and product, protected at rest. The aux request is
/// <c>getCachedOrFreshTokenReq</c>: like Ubisoft Connect (one blob per account), the stored token answers whatever
/// challenge the game sends, and Denuvo sends <c>invalidateCachedTokenReq</c> when it rejects one. Watch Dogs 2
/// sends a different challenge on every launch, so the token is not tied to a challenge.
/// </summary>
public sealed class UbisoftActivationCache(string providerRoot, ICredentialProtector protector)
{
    private readonly string _root = Path.Combine(Path.GetFullPath(providerRoot), "activations");

    public byte[]? Read(string userId, uint productId)
    {
        var path = PathFor(userId, productId);
        try
        {
            return File.Exists(path) ? Convert.FromBase64String(protector.Unprotect(File.ReadAllText(path))) : null;
        }
        // A damaged or foreign entry is treated as absent; the next issuance replaces it.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or CryptographicException)
        {
            return null;
        }
    }

    public void Write(string userId, uint productId, byte[] token)
    {
        var path = PathFor(userId, productId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, protector.Protect(Convert.ToBase64String(token)));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Remove(string userId, uint productId)
    {
        var path = PathFor(userId, productId);
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string PathFor(string userId, uint productId) => Path.Combine(_root,
        // User IDs are opaque server values, never used unchecked as path components.
        ProviderDataPaths.GameFileKey(new GameId(UbisoftLauncherProvider.ProviderId, userId)),
        productId.ToString(CultureInfo.InvariantCulture) + ".dat");
}
