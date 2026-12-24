using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace Crimson.Providers.Ea;

public sealed record EaInstalledFile(string Path, long Size, uint Crc32)
{
    // Older installed.json files tracked every path as owned. Settable because the source-generated serializer resets
    // an init-only property to false when the file lacks it.
    public bool IsOwned { get; set; } = true;
}
public sealed record EaInstalledGame
{
    public required string OfferId { get; init; }
    public required string InstallPath { get; init; }
    public required string ManifestPath { get; init; }
    public required string Locale { get; init; }
    public string Version { get; init; } = "";
    public bool NeedsRepair { get; init; }
    public bool SetupPending { get; init; }
    /// <summary>The first install has not completed yet, so cancelling it removes the game instead of leaving it to repair.</summary>
    public bool InstallPending { get; init; }
    public DateTimeOffset InstalledAt { get; init; }
    public IReadOnlyList<EaInstalledFile> Files { get; init; } = [];
    public long InstallBytes => Files.Sum(file => file.Size);
}

public sealed class EaInstalledStore(string providerRoot, ILogger? log = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private Dictionary<string, EaInstalledGame> _games = new(StringComparer.Ordinal);
    private bool _loaded;
    public string ProviderRoot { get; } = Path.GetFullPath(providerRoot);
    private string RecordPath => Path.Combine(ProviderRoot, "installed.json");
    public event Action<string>? Changed;
    public EaInstalledGame? Find(string offerId) { lock (_sync) return _games.GetValueOrDefault(offerId); }
    public IReadOnlyList<EaInstalledGame> Games { get { lock (_sync) return _games.Values.ToArray(); } }

    public async Task Load(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { await LoadLocked(ct, forWrite: false); }
        finally { _gate.Release(); }
    }
    private async Task LoadLocked(CancellationToken ct, bool forWrite)
    {
        if (_loaded) return;
        var file = RecordPath;
        var games = new Dictionary<string, EaInstalledGame>(StringComparer.Ordinal);
        if (File.Exists(file))
        {
            try { games = Parse(await File.ReadAllTextAsync(file, ct)); }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                // A damaged record must not empty the library or block every operation. A corrupt file is kept as a
                // copy because the next save replaces it; one that cannot be read right now is never overwritten
                // and is read again by the next load.
                log?.Warning("EA installed-games record could not be loaded ({ErrorType})", error.GetType().Name);
                if (error is not JsonException || !TryPreserve(file))
                {
                    if (forWrite) throw;
                    return;
                }
            }
        }
        lock (_sync) _games = games;
        _loaded = true;
    }
    private bool TryPreserve(string file)
    {
        try
        {
            File.Copy(file, file + ".corrupt", overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log?.Warning("EA installed-games record could not be preserved ({ErrorType})", error.GetType().Name);
            return false;
        }
    }
    private static Dictionary<string, EaInstalledGame> Parse(string json)
    {
        var games = new Dictionary<string, EaInstalledGame>(StringComparer.Ordinal);
        foreach (var game in JsonSerializer.Deserialize(json, EaJsonContext.Default.EaInstalledGameArray) ?? [])
        {
            if (game is null || string.IsNullOrWhiteSpace(game.OfferId) || string.IsNullOrWhiteSpace(game.InstallPath) ||
                !Path.IsPathFullyQualified(game.InstallPath)) continue;
            games[game.OfferId] = game with { Files = game.Files ?? [] };
        }
        return games;
    }
    public async Task Save(EaInstalledGame game, CancellationToken ct)
    {
        var normalized = game with { InstallPath = EaPaths.Root(game.InstallPath), ManifestPath = EaPaths.Relative(game.ManifestPath) };
        foreach (var file in normalized.Files) EaPaths.Relative(file.Path);
        await Change(game.OfferId, normalized, ct);
    }
    public Task Remove(string offerId, CancellationToken ct) => Change(offerId, null, ct);
    private async Task Change(string id, EaInstalledGame? game, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await LoadLocked(ct, forWrite: true);
            Dictionary<string, EaInstalledGame> next;
            lock (_sync) next = new(_games, StringComparer.Ordinal);
            if (game is null) next.Remove(id); else next[id] = game;
            await EaFile.WriteAtomic(RecordPath,
                JsonSerializer.Serialize(next.Values.ToArray(), EaJsonContext.Default.EaInstalledGameArray), ct);
            lock (_sync) _games = next;
        }
        finally { _gate.Release(); }
        Changed?.Invoke(id);
    }
}
