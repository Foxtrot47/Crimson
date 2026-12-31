using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;
using Serilog;

namespace Crimson.Providers;

/// <summary>Searches every registered store; each result retains its origin for navigation.</summary>
public sealed class LauncherStores(LauncherRegistry registry, ILogger? log = null)
{
    public IReadOnlyList<ILauncherProvider> Providers => registry.Providers.Where(provider => provider.Store is not null).ToList();
    public bool HasStores => Providers.Count > 0;

    /// <param name="onPartialResults">
    /// Receives the first stores' products while later ones are still searching. Each list only adds to the end of the previous one.
    /// </param>
    public async Task<IReadOnlyList<StoreProduct>> SearchStore(string query, CancellationToken cancellationToken = default,
        Action<IReadOnlyList<StoreProduct>>? onPartialResults = null)
    {
        var searches = Providers.Select(async provider =>
        {
            try
            {
                var products = await provider.Store!.SearchStore(query, cancellationToken);
                if (products.Any(product => product.ProviderId != provider.Id))
                    throw new InvalidOperationException("Store returned a foreign product identity.");
                return products;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                log?.Warning(ex, "Could not search store for {ProviderId}", provider.Id);
                return (IReadOnlyList<StoreProduct>)[];
            }
        }).ToArray();
        var products = new List<StoreProduct>();
        foreach (var search in searches)
        {
            if (!search.IsCompleted && products.Count > 0) onPartialResults?.Invoke(products.ToArray());
            products.AddRange(await search);
            cancellationToken.ThrowIfCancellationRequested();
        }
        return products;
    }

    public string DisplayName(string providerId) => registry.Get(providerId).Store?.DisplayName
        ?? registry.Get(providerId).DisplayName;
    public StoreDestination ProductDestination(StoreProduct product) => new(product.ProviderId,
        registry.Get(product.ProviderId).Store?.CreateProductUri(product.ProductId)
            ?? throw new NotSupportedException("Provider does not supply a store."));

    public void ClearCache()
    {
        foreach (var provider in Providers)
        {
            try { provider.Store!.ClearCache(); }
            catch (Exception ex) { log?.Warning(ex, "Could not clear the {ProviderId} store cache", provider.Id); }
        }
    }
}
