using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Resources;
using static Crimson.Providers.Ubisoft.Protocol.UbisoftWire;

namespace Crimson.Providers.Ubisoft.Protocol;

/// <summary>The account the SDK's <c>InitRsp.account</c> reports.</summary>
internal sealed record UbisoftAccount(string UserId, string Username, string NameOnPlatform, string Email, string Country)
{
    /// <summary>From the live <c>/v3/users/me</c> profile.</summary>
    public static UbisoftAccount FromProfile(string userId, JsonElement profile) => new(userId, Text(profile, "username"),
        Text(profile, "nameOnPlatform"), Text(profile, "email"), Text(profile, "country"));

    /// <summary>From the stored sign-in, for an offline launch.</summary>
    public static UbisoftAccount FromSession(UbisoftSession session) =>
        new(session.UserId, session.Name, session.Name, session.Email, session.Country);

    private static string Text(JsonElement profile, string key) =>
        profile.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}

/// <summary>
/// Generated IPC state for one account/game launch. Serves both runtime SDKs: R1 (<c>uplay_r1</c>) asks for the
/// session once or twice; R2 (<c>uplay_r2</c>) asks about ten times over parallel connections, requests friends,
/// achievements and its product list, and treats a missing answer or a missing requested subsystem in the session as fatal.
/// An offline <paramref name="pc"/> session is reported the way Ubisoft Connect's offline mode does: not connected, in
/// offline mode, without a ticket.
/// </summary>
internal sealed class UbisoftGameSession(UbisoftSession login, UbisoftLaunchPlan plan, UbisoftPcSession pc,
    UbisoftAccount account, IUbisoftTickets tickets, UbisoftActivationCache activations)
{
    private const ulong ResultOk = 1, ResultFailed = 2, ResultUnavailable = 8;
    // initReq subsystem flags whose answers the R2 SDK requires once requested.
    private const int SubsystemFriends = 4, SubsystemInstall = 8, SubsystemMultiplayer = 9, SubsystemProducts = 11;
    // One issuance, plus one more after Denuvo rejects the token it was given; never a loop of activations.
    private const int MaximumIssuances = 2;

    // Only addons the live PC session also lists for validation are reported to the game.
    private readonly IReadOnlyList<uint> _addons = plan.AddonIds.Intersect(pc.AddonsToValidate).ToList();
    private readonly SemaphoreSlim _activationGate = new(1, 1);
    // The token every process of this launch receives: EAC's protected game asks again with a new challenge. A failed
    // issuance is kept too, so an IPC retry cannot silently consume another activation after a timeout.
    private Task<byte[]>? _token;
    private int _issuances;
    internal byte[]? SessionResponse(byte[] request)
    {
        var fields = Read(request);
        if (fields.Has(7)) return FriendsResponse(Read(fields.Data(7)));
        if (fields.Has(8)) return AchievementResponse(Read(fields.Data(8)));
        if (fields.Has(23)) return ProductResponse(Read(fields.Data(23)));
        if (fields.Has(13)) return InstallerResponse(Read(fields.Data(13)));
        return fields.Has(1) ? InitResponse(Read(fields.Data(1))) : null;
    }

    private byte[]? InstallerResponse(IReadOnlyList<Field> installer) => installer.Has(1)
        ? Bytes(10, Bytes(1, Message(Integer(1, 1), Bytes(2, []), Text(3, plan.Language))))
        : null;

    private byte[] InitResponse(IReadOnlyList<Field> init)
    {
        if (init.Number(1) != plan.ProductId) throw new InvalidDataException("Ubisoft session requested another product.");
        if (plan.ApplicationId is null) throw new InvalidOperationException("Game application ID is unavailable.");
        bool Requested(int subsystem) => init.Number(subsystem) != 0;
        var consumables = plan.SdkProducts.Where(product => product.Type == UbisoftSdkProduct.TypeConsumable)
            .Select(product => Bytes(9, Message(Integer(1, product.ProductId), Integer(2, product.Balance))));
        // R2 logs "GetGameChunks failed: chunks list is empty" without one installed chunk.
        var install = Requested(SubsystemInstall)
            ? Bytes(14, Message(Integer(1, 1), Bytes(2, Bytes(1, Message(Integer(1, 0), Integer(2, 1), Text(3, "")))),
                Text(3, plan.Language)))
            : [];
        // "Client must give an initial list of Friends, even if empty"; Crimson has no friends list to give.
        var friends = Requested(SubsystemFriends) ? Bytes(18, Integer(2, 1)) : Bytes(18, []);
        // "Client must give an initial game session, even if empty".
        var multiplayer = Requested(SubsystemMultiplayer) ? Bytes(20, Integer(2, 1)) : [];
        // InitRsp: result, account, connected (3), gameUplayId, uplayIds, gameCdKeys, isInOfflineMode (7), upcTicket (8), ...
        return Bytes(1, Message(Integer(1, 1), Bytes(2, IdentityMessage()), Integer(3, pc.Offline ? 0u : 1u),
            Integer(4, plan.ProductId),
            Message(pc.OwnedProducts.Select(p => Integer(5, p)).ToArray()),
            Bytes(6, Message(Integer(1, plan.ProductId), Text(2, ""))), Integer(7, pc.Offline ? 1u : 0u), Bytes(8, pc.PcTicket),
            Bytes(11, Integer(1, 0)), Integer(12, 0), Message(consumables.ToArray()), install,
            Bytes(15, Message(Integer(1, 1), Integer(2, 3))),
            // PoC compatibility metrics, not a claim to have benchmarked the current PC.
            Bytes(16, Message(Integer(1, 6211), Integer(2, 22395), Float(3, 1))),
            Bytes(17, Text(1, plan.SaveDirectory)), friends, Bytes(19, Message(Integer(1, 1), Integer(2, 1))),
            multiplayer, Bytes(21, Integer(2, 1)), Bytes(22, Text(1, plan.ApplicationId)),
            Requested(SubsystemProducts) ? Bytes(23, []) : []));
    }

    private byte[] IdentityMessage() => Message(Text(1, account.UserId), Text(2, account.Username),
        Text(3, account.NameOnPlatform), Text(4, account.Email), Text(5, ""), Text(6, account.Country));

    /// <summary>Friend requests are acknowledged by request ID; Crimson has no friends list to return.</summary>
    private static byte[]? FriendsResponse(IReadOnlyList<Field> request)
    {
        if (request.FirstOrDefault(field => field.WireType == 2) is not { } operation) return null;
        var operationFields = Read(operation.Data);
        if (!operationFields.Has(1)) return null;
        return Bytes(4, Bytes(12, Message(Integer(1, operationFields.Number(1)), Integer(2, ResultOk))));
    }

    /// <summary>
    /// A get (1) is answered with an empty list in its own reply field; the SDK ignores an earn reply to a get.
    /// Image (2) and earn (3) are reported unavailable rather than claimed.
    /// </summary>
    private static byte[]? AchievementResponse(IReadOnlyList<Field> request)
    {
        if (request.FirstOrDefault(field => field.Number is >= 1 and <= 3 && field.WireType == 2) is not { } operation)
            return null;
        var operationFields = Read(operation.Data);
        if (!operationFields.Has(1)) return null;
        var result = operation.Number == 1 ? ResultOk : ResultUnavailable;
        return Bytes(5, Bytes(operation.Number, Message(Integer(1, operationFields.Number(1)), Integer(2, result))));
    }

    private byte[]? ProductResponse(IReadOnlyList<Field> request)
    {
        if (!request.Has(1)) return null;
        var list = Read(request.Data(1));
        if (!list.Has(1)) return null;
        var id = list.Number(1);
        var account = list.String(3);
        if (list.Number(2) != 0 || (account.Length > 0 && account != login.UserId))
            return Bytes(15, Bytes(1, Message(Integer(1, id), Integer(2, ResultFailed))));
        var products = plan.SdkProducts.Select(product => Bytes(3, Message(Integer(1, product.ProductId),
            Integer(2, product.Type), Integer(3, product.Owned ? 1u : 4u), Integer(4, product.State),
            product.Type == UbisoftSdkProduct.TypeConsumable ? Integer(5, product.Balance) : [],
            Integer(6, product.Activation))));
        return Bytes(15, Bytes(1, Message(Integer(1, id), Integer(2, ResultOk), Message(products.ToArray()))));
    }
    /// <summary>Returns null for <c>invalidateCachedTokenReq</c> alone: the aux protocol defines no reply to it.</summary>
    internal async Task<byte[]?> AuxResponse(byte[] request, uint launcherPid, CancellationToken token)
    {
        var fields = Read(request);
        var id = fields.Number(1);
        return fields.Has(2) ? AuxInitResponse(id, Read(fields.Data(2)), launcherPid)
            : await AuxActivationResponse(id, Read(fields.Data(3)), token);
    }

    private byte[] AuxInitResponse(ulong id, IReadOnlyList<Field> init, uint launcherPid)
    {
        if (init.Number(1) != plan.ProductId) throw new InvalidDataException("Ubisoft aux requested another product.");
        return Message(Integer(1, id), Bytes(2, Message(Integer(1, 1), Integer(2, launcherPid),
            Message(_addons.Select(p => Integer(3, p)).ToArray()))));
    }

    private async Task<byte[]?> AuxActivationResponse(ulong id, IReadOnlyList<Field> activation, CancellationToken token)
    {
        if (activation.Has(1)) await InvalidateAsync(token);
        if (!activation.Has(2)) return null;
        var challenge = Read(activation.Data(2)).Data(2);
        if (challenge.Length == 0) throw new InvalidDataException("Ubisoft aux activation has no challenge.");
        var answer = await Answer(challenge, token);
        return Message(Integer(1, id), Bytes(3, Bytes(2, Message(Integer(2, 1), Integer(3, 0), Bytes(4, answer), Bytes(5, [])))));
    }

    /// <summary>Denuvo rejected the token it was given: forget it here and on disk so the next request issues a fresh one.</summary>
    private async Task InvalidateAsync(CancellationToken token)
    {
        await _activationGate.WaitAsync(token);
        try
        {
            activations.Remove(login.UserId, plan.ProductId);
            if (_token is { IsCompletedSuccessfully: true }) _token = null;
        }
        finally { _activationGate.Release(); }
    }

    private async Task<byte[]> Answer(byte[] challenge, CancellationToken token)
    {
        await _activationGate.WaitAsync(token);
        try
        {
            if (_token is null && activations.Read(login.UserId, plan.ProductId) is { } cached) _token = Task.FromResult(cached);
            if (_token is null)
            {
                // A Denuvo token can only be issued online; offline, only one cached from an earlier launch works.
                if (pc.Offline) throw new UbisoftLaunchException(UiStrings.UbisoftOfflineActivationRequired);
                if (++_issuances > MaximumIssuances) throw new InvalidOperationException("Denuvo rejected every token issued for this launch.");
                _token = IssueAsync(challenge, token);
            }
            return await _token;
        }
        finally { _activationGate.Release(); }
    }

    private async Task<byte[]> IssueAsync(byte[] challenge, CancellationToken token)
    {
        var answer = await tickets.Activate(login.Ticket, login.SessionId, plan.ProductId, challenge, token);
        try { activations.Write(login.UserId, plan.ProductId, answer); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            // A cache write failure must not abort a launch after Ubisoft already issued a live token.
        }
        return answer;
    }
    internal static byte[] ProcessResponse() => Bytes(13, Message(Integer(1, 1), Integer(3, 1), Integer(4, 3), Integer(6, 0)));
}
