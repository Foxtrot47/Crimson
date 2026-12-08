using System.Linq;
using Crimson.Providers;

namespace Crimson.Updates;

public enum UpdateBlock
{
    None,
    /// <summary>Installs, updates or downloads are running or queued.</summary>
    Operations,
    /// <summary>A game is running; Crimson must stay up to sync its cloud saves afterwards.</summary>
    RunningGame
}

/// <summary>Decides whether Crimson can safely exit to apply an update.</summary>
public sealed class UpdateGate(LauncherRegistry registry, LauncherInstaller installer, LauncherLibrary library)
{
    public UpdateBlock GetBlock()
    {
        if (installer.CurrentOperation is { IsActive: true } || installer.GetQueueOperations().Count > 0)
            return UpdateBlock.Operations;
        var running = library.CachedGames.Any(game =>
            registry.Get(game.Id.ProviderId).Library is IGameDetailsSource details &&
            details.IsRunning(game.Id.ToString()));
        return running ? UpdateBlock.RunningGame : UpdateBlock.None;
    }
}
