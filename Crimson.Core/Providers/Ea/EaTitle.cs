using System;
using System.Collections.Generic;
using System.Linq;

namespace Crimson.Providers.Ea;

/// <summary>
/// How one supported game is licensed, started and supervised. Every value was established for that title alone; EA games
/// do not share a launch protocol.
/// </summary>
public sealed record EaTitle(string ContentId)
{
    public EaMachineBinding MachineBinding { get; init; }

    /// <summary>The game talks to the EA SDK server on the loopback ports.</summary>
    public bool UsesSdk { get; init; }

    /// <summary>The game trades a fresh SDK ticket for its license, which needs the build's license key.</summary>
    public bool ExchangesLicense { get; init; }

    /// <summary>OAuth clients the game may request authorization codes for.</summary>
    public IReadOnlyList<string> AuthClients { get; init; } = [];

    /// <summary>Process names that keep the session alive after the started process exits. Empty when its process tree is enough.</summary>
    public IReadOnlyList<string> Processes { get; init; } = [];

    /// <summary>Executable that opens the game's own menu, for games whose package has no launcher for it.</summary>
    public string? MenuExecutable { get; init; }

    public string MenuArguments { get; init; } = "";

    public EaBattlelogTitle? Battlelog { get; init; }
}

/// <summary>How a game's activation library identifies the computer its license is bound to.</summary>
public enum EaMachineBinding
{
    /// <summary>The <c>pc_sign</c> fingerprint.</summary>
    Fingerprint,

    /// <summary>The hash of the first Origin activation library.</summary>
    Legacy,

    /// <summary>The hash of EA Access DRM (<c>Core\awc.dll</c>), which predates Origin.</summary>
    AccessDrm
}

public sealed record EaBattlelogTitle(string MasterTitleId, string Launcher);

public static class EaTitles
{
    public const string BfnContentId = "194814";
    public const string MohpaContentId = "1019521";
    public const string Bf3ContentId = "71067";
    public const string Bf4ContentId = "1011577";
    public const string UnravelTwoContentId = "1035049";

    public static IReadOnlyList<EaTitle> All { get; } =
    [
        new(BfnContentId)
        {
            UsesSdk = true,
            AuthClients = ["PVZGW3-PC-SERVER-BLAZE"],
            Processes = ["PVZBattleforNeighborville"]
        },
        new(MohpaContentId) { MachineBinding = EaMachineBinding.Legacy },
        new(Bf3ContentId)
        {
            MachineBinding = EaMachineBinding.AccessDrm,
            Processes = ["bf3"],
            MenuExecutable = "bf3.exe",
            MenuArguments = "-webMode SPOFFLINE"
        },
        new(Bf4ContentId)
        {
            MachineBinding = EaMachineBinding.Legacy,
            UsesSdk = true,
            AuthClients = ["GOS-BlazeServer-BF4-PC", "battlelog", "sparta-backend-as-user-pc"],
            Processes = ["bf4", "BFLauncher", "BF4WebHelper", "ActivationUI"],
            MenuExecutable = "bf4.exe",
            Battlelog = new EaBattlelogTitle("76889", "BFLauncher.exe")
        },
        new(UnravelTwoContentId)
        {
            UsesSdk = true,
            ExchangesLicense = true,
            Processes = ["UnravelTwo", "ActivationUI"]
        }
    ];

    public static EaTitle? Find(string contentId) => All.FirstOrDefault(title => title.ContentId == contentId);
}
