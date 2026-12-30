using System.Collections.Generic;
using System.Linq;

namespace Crimson.Providers.Ea;

/// <summary>
/// How one game is licensed, started and supervised. Listed titles carry what was established for them; the rest are worked out
/// from their installation by <see cref="EaLaunch"/>.
/// </summary>
public sealed record EaTitle(string ContentId)
{
    /// <summary>False for games older than EA's activation library, which start without a license.</summary>
    public bool NeedsLicense { get; init; } = true;

    public EaMachineBinding MachineBinding { get; init; }

    /// <summary>The content ID EA licenses to the user, when it differs from the one the game looks its license up by.</summary>
    public string LicensedContentId { get => field ?? ContentId; init; }

    /// <summary>Nobody has confirmed that Crimson starts this game.</summary>
    public bool Untested { get; init; }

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
    AccessDrm,

    /// <summary>The Access DRM fields, hashed by an early Origin activation library that already reads its license file format.</summary>
    OriginAccess
}

public sealed record EaBattlelogTitle(string MasterTitleId, string Launcher)
{
    /// <summary>
    /// The launcher stays to relay the game's status to Battlelog's page, and can outlive a game that never opens its status pipe.
    /// </summary>
    public bool LauncherOutlivesGame { get; init; }

    /// <summary>
    /// EA's servers often leave the server's host account out of a join. The game then crashes while connecting, also when EA's own app
    /// started it.
    /// </summary>
    public bool ServersFailJoins { get; init; }

    /// <summary>
    /// Expansions that are part of the game's own package: the offer Battlelog knows each by, and one of its map folders. Battlelog
    /// refuses servers whose rotation needs an expansion the player owns but does not have. Separately installed ones need no entry.
    /// </summary>
    public IReadOnlyList<(string OfferId, string MapFolder)> Expansions { get; init; } = [];
}

public static class EaTitles
{
    public const string BfnContentId = "194814";
    public const string MohpaContentId = "1019521";
    public const string Bf3ContentId = "71067";
    public const string Bf4ContentId = "1011577";
    public const string BfHardlineContentId = "1013920";
    public const string BfBadCompany2ContentId = "bfbc2_dd";
    public const string UnravelTwoContentId = "1035049";
    public const string NfsPaybackContentId = "1035208";
    public const string NfsRivalsContentId = "1013163";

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
            MenuArguments = "-webMode SPOFFLINE",
            Battlelog = new EaBattlelogTitle("50182", "BF3WebHelper.exe")
            {
                LauncherOutlivesGame = true,
                ServersFailJoins = true,
                Expansions =
                [
                    ("OFB-EAST:41331", "Data/Win32/Levels/XP1_001"), // Back to Karkand
                    ("OFB-EAST:50631", "Data/Win32/Levels/XP2_Factory"), // Close Quarters
                    ("OFB-EAST:51080", "Data/Win32/Levels/XP3_Alborz"), // Armored Kill
                    ("OFB-EAST:55172", "Data/Win32/Levels/XP4_FD"), // Aftermath
                    ("OFB-EAST:109546437", "Data/Win32/Levels/XP5_001") // End Game
                ]
            }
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
        new(BfHardlineContentId)
        {
            // Its package only lists Battlelog's launcher.
            MachineBinding = EaMachineBinding.Legacy,
            UsesSdk = true,
            Processes = ["bfh", "ActivationUI"],
            MenuExecutable = "bfh.exe",
            Untested = true
        },
        new(BfBadCompany2ContentId)
        {
            NeedsLicense = false,
            Processes = ["BFBC2Game"],
            MenuExecutable = "BFBC2Game.exe"
        },
        new(UnravelTwoContentId)
        {
            UsesSdk = true,
            ExchangesLicense = true,
            Processes = ["UnravelTwo", "ActivationUI"]
        },
        new(NfsPaybackContentId)
        {
            MachineBinding = EaMachineBinding.Legacy,
            UsesSdk = true,
            ExchangesLicense = true,
            AuthClients = ["NFS18-PC-Server", "NFS18-PC-Client"],
            Processes = ["NeedForSpeedPayback", "ActivationUI"]
        },
        new(NfsRivalsContentId)
        {
            MachineBinding = EaMachineBinding.OriginAccess,
            UsesSdk = true,
            Processes = ["NFS14", "ActivationUI"]
        }
    ];

    public static EaTitle? Find(string contentId) => All.FirstOrDefault(title => title.ContentId == contentId);
}
