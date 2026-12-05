// WaxRelicOrder.cs -- optimal pickup order for Toy Box wax relics.
//
// Toy Box (Act 2 Ancient Tezcatara) offers multiple relic rewards stamped
// `IsWax = true` on NRewardsScreen. Every 3 combats, `ToyBox.AfterCombatEnd`
// melts the LEFTMOST unmelted wax relic (`Owner.Relics.FirstOrDefault(r =>
// r.IsWax && !r.IsMelted)`). Because relics are appended left-to-right in
// pickup order:
//   * Pick #1 sits leftmost  -> melts FIRST  (3 combats).
//   * Pick #N sits rightmost -> survives LONGEST (3*N combats / Act 3 Boss).
//
// Therefore the optimal order is:
//   Tier 0: Pure one-shot on-pickup relics (`AfterObtained` only: Old Coin,
//           Strawberry, Pear, Mango, Potion Belt, War Paint, Whetstone, ...).
//           Their full effect lands immediately on pickup, so melting them
//           3 combats later costs ZERO! Even if Instinct rates Old Coin high,
//           taking it first absorbs an early melt for free.
//   Tier 1: Ongoing passive relics, ordered WEAKEST -> STRONGEST by reversing
//           Instinct's raw best-to-worst ranking (preserving logit order even
//           when softmax shares round to 0.0000).
//
// Game-free (no Godot, no sts2.dll) so tests/unit pins every rule.

using System;
using System.Collections.Generic;
using System.Linq;

namespace SpireMentor;

internal sealed record WaxOffer(int Index, string Id, string Label);

internal sealed record WaxRankedItem(
    int Index,
    string Id,
    string Label,
    bool FreeToMelt,
    int RankOrder,
    int TotalCount,
    double? NeuralShare);

internal static class WaxRelicOrder
{
    /// <summary>
    /// Relics whose entire effect resolves immediately on pickup
    /// (<c>AfterObtained</c>) with no ongoing combat/run listener (or that
    /// expire naturally within 3 combats like Neow's Lament), so melting them
    /// later costs zero value. Derived from STS2 v0.114.0 relic definitions.
    /// </summary>
    private static readonly HashSet<string> FreeToMeltIds = new(StringComparer.OrdinalIgnoreCase)
    {
        // Common / Uncommon / Rare pool (Toy Box's main grab bag)
        "STRAWBERRY",
        "PEAR",
        "MANGO",
        "OLD_COIN",
        "POTION_BELT",
        "WAR_PAINT",
        "WHETSTONE",
        "NEOWS_LAMENT",
        // Shop / Event / Ancient one-shot on-pickup relics
        "ALCHEMICAL_COFFER",
        "ARCANE_SCROLL",
        "ARCHAIC_TOOTH",
        "ASTROLABE",
        "BEAUTIFUL_BRACELET",
        "BIG_MUSHROOM",
        "BLOOD_SOAKED_ROSE",
        "CALLING_BELL",
        "CAULDRON",
        "CLAWS",
        "CURSED_PEARL",
        "DISTINGUISHED_CAPE",
        "DOLLYS_MIRROR",
        "DOWSING_ROD",
        "DUSTY_TOME",
        "ELECTRIC_SHRYMP",
        "EMPTY_CAGE",
        "FAKE_LEES_WAFFLE",
        "FAKE_MANGO",
        "FRAGRANT_MUSHROOM",
        "GLASS_EYE",
        "GNARLED_HAMMER",
        "GOLDEN_PEARL",
        "HEFTY_TABLET",
        "JEWELRY_BOX",
        "KALEIDOSCOPE",
        "KIFUDA",
        "LARGE_CAPSULE",
        "LEAD_PAPERWEIGHT",
        "LEAFY_POULTICE",
        "LEES_WAFFLE",
        "LOOMING_FRUIT",
        "LOST_COFFER",
        "MASSIVE_SCROLL",
        "NEOWS_BONES",
        "NEOWS_SACRIFICE",
        "NEOWS_TALISMAN",
        "NEOWS_TORMENT",
        "NEW_LEAF",
        "NUTRITIOUS_OYSTER",
        "NUTRITIOUS_SOUP",
        "ORRERY",
        "PAELS_CLAW",
        "PAELS_HORN",
        "PANDORAS_BOX",
        "PHIAL_HOLSTER",
        "POMANDER",
        "PRECARIOUS_SHEARS",
        "PRECISE_SCISSORS",
        "PRESERVED_FOG",
        "PUNCH_DAGGER",
        "ROYAL_STAMP",
        "SAND_CASTLE",
        "SCROLL_BOXES",
        "SEA_GLASS",
        "SERE_TALON",
        "SIGNET_RING",
        "SMALL_CAPSULE",
        "STORYBOOK",
        "TANXS_WHISTLE",
        "TINY_HOUSE",
        "TOUCH_OF_OROBAS",
        "TRI_BOOMERANG",
        "YUMMY_COOKIE",
    };

    /// <summary>Normalize a relic id (strip optional <c>RELIC.</c> prefix).</summary>
    public static string NormalizeId(string? relicId)
    {
        if (string.IsNullOrWhiteSpace(relicId))
        {
            return "";
        }
        string key = relicId.Trim();
        int dot = key.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < key.Length)
        {
            key = key[(dot + 1)..];
        }
        return key.ToUpperInvariant();
    }

    /// <summary>True when melting this relic later loses zero ongoing effect.</summary>
    public static bool IsFreeToMelt(string? relicId)
    {
        string norm = NormalizeId(relicId);
        return norm.Length > 0 && FreeToMeltIds.Contains(norm);
    }

    /// <summary>
    /// Compute optimal Toy Box pickup order (1st = melt earliest -> last =
    /// survive longest) from the offered wax relics and Instinct's best-to-worst
    /// relic ranking (<paramref name="neuralBestToWorst"/>).
    /// </summary>
    public static List<WaxRankedItem> OrderForMelt(
        IReadOnlyList<WaxOffer> offers,
        IReadOnlyList<(int Index, double? Share)> neuralBestToWorst)
    {
        if (offers.Count == 0)
        {
            return new List<WaxRankedItem>();
        }

        // Map each option index -> its best-to-worst rank (0 = strongest) and share.
        // Instinct already emits options in strict descending raw probability order,
        // so higher neuralRank = weaker relic = should be picked earlier.
        var neuralRank = new Dictionary<int, int>();
        var neuralShare = new Dictionary<int, double?>();
        for (int r = 0; r < neuralBestToWorst.Count; r++)
        {
            (int idx, double? share) = neuralBestToWorst[r];
            if (!neuralRank.ContainsKey(idx))
            {
                neuralRank[idx] = r;
                neuralShare[idx] = share;
            }
        }

        int total = offers.Count;
        // Unscored/unknown relics sit near the middle-early end so they neither
        // displace known free-to-melt one-shots nor steal the rightmost slot from
        // a top-ranked known ongoing relic.
        int fallbackRank = neuralBestToWorst.Count > 0 ? neuralBestToWorst.Count : total;

        var ordered = offers
            .Select(o => new
            {
                Offer = o,
                Free = IsFreeToMelt(o.Id),
                // Higher rank number = weaker relic = pick EARLIER.
                WeaknessRank = neuralRank.TryGetValue(o.Index, out int r) ? r : fallbackRank,
                Share = neuralShare.TryGetValue(o.Index, out double? s) ? s : null,
            })
            .OrderByDescending(x => x.Free)              // Tier 0: free-to-melt one-shots FIRST
            .ThenByDescending(x => x.WeaknessRank)       // Tier 1: weakest ongoing first -> strongest last
            .ThenBy(x => x.Offer.Index)                  // deterministic tie-breaker
            .ToList();

        var result = new List<WaxRankedItem>(total);
        for (int i = 0; i < ordered.Count; i++)
        {
            var x = ordered[i];
            result.Add(new WaxRankedItem(
                Index: x.Offer.Index,
                Id: x.Offer.Id,
                Label: x.Offer.Label,
                FreeToMelt: x.Free,
                RankOrder: i + 1,
                TotalCount: total,
                NeuralShare: x.Share));
        }
        return result;
    }

    /// <summary>Short human-readable role tag explaining why this relic sits at this position.</summary>
    public static string RoleTag(WaxRankedItem item, bool zh)
    {
        if (item.FreeToMelt)
        {
            return zh ? "拾取即生效 · 融化无损" : "instant · free melt";
        }
        if (item.RankOrder == item.TotalCount)
        {
            return zh ? "最后拿 · 留最久" : "pick last · survives longest";
        }
        if (item.RankOrder == 1)
        {
            return zh ? "先拿 · 最早融" : "pick first · melts earliest";
        }
        if (item.TotalCount >= 4 && item.RankOrder == item.TotalCount - 1)
        {
            return zh ? "晚拿 · 较持久" : "pick late · lasts long";
        }
        if (item.TotalCount >= 4 && item.RankOrder == 2)
        {
            return zh ? "早拿 · 次早融" : "pick early";
        }
        return zh ? "中位" : "mid";
    }
}
