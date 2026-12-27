using System;
using System.Collections.Generic;
using System.Linq;

namespace Crimson.Providers.Ea;

/// <summary>Links add-ons that have their own package to the game whose folder they install into. EA groups both under one master title.</summary>
internal static class EaAddons
{
    /// <summary>The account's add-ons for a game that can be installed separately.</summary>
    public static IEnumerable<EaOffer> Of(EaOffer game, EaCatalog catalog) =>
        catalog.Snapshot?.Offers.Where(offer => offer.IsAddon && offer.CanInstall && SharesTitle(offer, game)) ?? [];

    /// <summary>The game an add-on belongs to, preferring an installed one when several editions are owned; otherwise the given offer.</summary>
    public static string GameOf(string offerId, EaCatalog catalog, EaInstalledStore installed)
    {
        if (installed.Find(offerId)?.BaseOfferId is { } recorded) return recorded;
        var offers = catalog.Snapshot?.Offers ?? [];
        if (offers.FirstOrDefault(offer => offer.OfferId == offerId) is not { IsAddon: true } addon) return offerId;
        var games = offers.Where(offer => offer.IsBaseGame && offer.CanInstall && SharesTitle(offer, addon))
            .Select(offer => offer.OfferId).ToArray();
        return games.FirstOrDefault(id => installed.Find(id) is not null) ?? games.FirstOrDefault() ?? offerId;
    }

    private static bool SharesTitle(EaOffer first, EaOffer second) =>
        first.MasterTitleId.Length > 0 && first.MasterTitleId.Equals(second.MasterTitleId, StringComparison.Ordinal);
}
