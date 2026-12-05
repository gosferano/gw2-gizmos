namespace Gw2Gizmos.RecipeFinder.Model;

public class RecipeNode
{
    public int ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public int SellPricePerUnit { get; set; }
    public int BuyPricePerUnit { get; set; }
    public decimal CraftingCostPerUnit { get; set; }

    // long, not int: material-promotion chains (e.g. promoting Copper Ore all the way up) multiply the required
    // count ~250x per tier, which blows past int.MaxValue and would wrap negative. The cycle guard keeps the
    // tree finite, but the quantities along it are still genuinely in the billions.
    public long Count { get; set; }

    // Expected yield per craft: 1 for ordinary recipes, but fractional for random-yield Mystic Forge recipes
    // (a Mystic Clover forge averages ~3.1, material promotions a wide range). Decimal, not rounded, so the
    // per-output craft cost stays exact.
    public decimal OutputItemCount { get; set; } = 1;

    /// <summary>Depth from the root (root = 0), set after the tree is built. Drives default expansion so a huge
    /// tree (a legendary's promotion chains) doesn't render every node at once and freeze the UI.</summary>
    public int Depth { get; set; }

    /// <summary>Whether this node is expanded by default in the craft tree — only the top couple of levels, so
    /// the rest renders lazily when the user expands it.</summary>
    public bool AutoExpand => Depth < 2;
    public bool IsCurrency { get; set; }

    /// <summary>For a currency a vendor exchange takes (<see cref="IsCurrency"/>), its coin value: the coin itself, or
    /// an account currency at its derived weight. A craft's currency (e.g. Research Notes) counts as 0.</summary>
    public decimal CurrencyValue { get; set; }

    /// <summary>A currency with a coin value, shown beside its amount in the craft tree.</summary>
    public bool HasCurrencyValue => IsCurrency && CurrencyValue > 0;

    /// <summary>For a currency a recipe takes (<see cref="IsCurrency"/>, e.g. Research Notes), its icon's URL.
    /// </summary>
    public string? CurrencyIconUrl { get; set; }

    /// <summary>How this item is acquired when that isn't crafting, the Mystic Forge or buying it: from its
    /// ingredients (e.g. "the legendary armory" for a Memory of Sunrise made from Sunrise) or by playing (e.g.
    /// "world completion", see <see cref="IsEarned"/>); null otherwise.</summary>
    public string? AcquiredVia { get; set; }

    /// <summary>What making it from its ingredients is, as the craft tree labels its cost: "craft", "exchange" (a
    /// vendor takes the ingredients for it) or "open" (it comes out of the container below it).</summary>
    public string CraftLabel { get; set; } = "craft";

    /// <summary>Whether this item is earned by playing (world completion, a reward track, …), set by the builder.
    /// Like a vendor item sold for a currency, it's obtainable without coin, so it counts as 0 rather than as an
    /// unknown that leaves its parent's craft cost incomplete.</summary>
    public bool IsEarned { get; set; }

    /// <summary>Whether some NPC vendor sells this item for <em>any</em> currency (coin, karma, laurels, …), set
    /// by the builder from the vendor catalog. An uncraftable, untradeable item that's still vendor-acquirable is
    /// obtainable (just not coin-priced), so it counts as known-cost rather than genuinely unpriceable.</summary>
    public bool IsVendorAcquirable { get; set; }

    /// <summary>Every recipe for it was ruled out on this branch, as each took an item further up (it would be made
    /// from itself), and it can't be bought: so it can't be had here, and recipes taking it are ruled out too. Set by
    /// the builder; never remembered across branches.</summary>
    public bool IsLoopBlocked { get; set; }

    public List<RecipeNode> Ingredients { get; set; } = new();
    public bool IsCraftable => Ingredients.Count > 0;

    /// <summary>
    /// Whether the craft cost leaves out parts that can't be bought (account-bound precursor-crafting parts like a
    /// Standing Stones Timepiece or Essence of Gloom, had from collections), which count as nothing in it, as
    /// gw2efficiency counts them. The tree marks such a cost as "plus" those parts.
    /// </summary>
    public bool CraftCostPartial => IsCraftable && !CraftCostKnown;

    // long: deep trees (e.g. the Agony Infusion doubling chain) push Count into the millions, so a copper
    // total of pricePerUnit * Count easily exceeds int.MaxValue (~214,748g) and would wrap negative.
    public long SellPrice => (long)SellPricePerUnit * Count;
    public long BuyPrice => (long)BuyPricePerUnit * Count;
    public decimal CraftingCost => CraftingCostPerUnit * Count;

    /// <summary>The ways a vendor sells this item — each offer keeps its full cost (all components together) and
    /// quantity. Set by the builder, simplest/cheapest first; empty when no vendor sells it.</summary>
    public IReadOnlyList<VendorOffer> VendorOffers { get; set; } = [];

    /// <summary>The cheapest offer for one bundle, used to pick what to show.</summary>
    public VendorOffer? PrimaryVendorOffer => VendorOffers.Count > 0 ? VendorOffers[0] : null;

    /// <summary>The cheapest offer scaled to this node's whole required <see cref="Count"/> (the buy column shows
    /// the cost for all of them, not one unit — matching the coin buy price, which is per-Count).</summary>
    public VendorOffer? PrimaryVendorPurchase => ScaleToCount(PrimaryVendorOffer);

    /// <summary>Every offer scaled to the whole <see cref="Count"/>, for the hover list.</summary>
    public IReadOnlyList<VendorOffer> VendorPurchases => VendorOffers.Select(ScaleToCount).OfType<VendorOffer>().ToList();

    /// <summary>Scale an offer's cost to acquire the node's whole <see cref="Count"/>: the number of bundles
    /// needed (rounded up) times each component, with the offer's quantity set to that whole count.</summary>
    private VendorOffer? ScaleToCount(VendorOffer? offer)
    {
        if (offer is null)
        {
            return null;
        }

        long bundles = (Count + offer.Quantity - 1) / offer.Quantity;
        return new VendorOffer(Count, offer.Cost.Select(cost => cost with { Amount = cost.Amount * bundles }).ToList());
    }

    /// <summary>The buy column shows a coin amount: the item has a trading-post or coin-vendor price.</summary>
    public bool HasCoinBuyPrice => BuyPrice > 0;

    /// <summary>The buy column shows the vendor cost (amounts + currency icons) instead of coin: no coin/TP price,
    /// but a vendor sells it for a currency.</summary>
    public bool ShowVendorPrice => BuyPrice <= 0 && PrimaryVendorOffer is not null;

    /// <summary>The buy column shows an em-dash: the item is genuinely unpurchasable — no trading-post offer and
    /// no vendor in any currency (account-bound). A 0 would read as "free".</summary>
    public bool ShowBuyDash => !HasCoinBuyPrice && !ShowVendorPrice;

    /// <summary>Coin-equivalent of the cheapest <em>valued</em> vendor offer, per single unit (each currency
    /// amount × its derived weight). Set by the builder; null when no offer could be valued. This lets a vendor
    /// purchase compete with the trading post and crafting in the cost model — it does not change the displayed
    /// vendor amount + icon.</summary>
    public decimal? VendorCoinCostPerUnit { get; set; }

    /// <summary>The vendor coin-equivalent to acquire this node's whole <see cref="Count"/>.</summary>
    public decimal? VendorCoinCost => VendorCoinCostPerUnit is { } perUnit ? perUnit * Count : null;

    /// <summary>The cheapest coin-equivalent way to buy this node — a trading-post / coin-vendor price or a
    /// valued vendor offer — or null when neither is known.</summary>
    private decimal? CheapestAcquisition()
    {
        decimal? coin = BuyPrice > 0 ? BuyPrice : null;
        return (coin, VendorCoinCost) switch
        {
            (not null, { } vendor) => Math.Min(coin.Value, vendor),
            (not null, null) => coin,
            (null, { } vendor) => vendor,
            _ => null,
        };
    }

    public bool IsProfitable =>
        CraftingCostPerUnit > 0 && (CraftingCostPerUnit < BuyPricePerUnit || SellPricePerUnit == 0);

    /// <summary>Crafting is strictly cheaper (or the only available way) to obtain this node — bolded in the
    /// recipe tree. When craft and buy are equal, neither is bolded; a 0 on either side means that option
    /// isn't available rather than "free". Parts that can't be bought count as nothing
    /// (<see cref="CraftCostPartial"/>).</summary>
    public bool CraftIsCheaper => IsCraftable && CraftingCost > 0 && (BuyPrice <= 0 || CraftingCost < BuyPrice);

    /// <summary>Buying is strictly cheaper (or the only available way) to obtain this node — bolded in the
    /// recipe tree. Equal craft/buy bolds neither.</summary>
    public bool BuyIsCheaper => BuyPrice > 0 && (!IsCraftable || CraftingCost <= 0 || BuyPrice < CraftingCost);

    /// <summary>
    /// The cheapest known cost to obtain this node as an ingredient of its parent — the lesser of buying
    /// it off the trading post or crafting it from its own ingredients — or <c>null</c> when neither is
    /// known. A missing trading-post price is treated as <em>unknown</em>, never as 0 — with one exception: an
    /// uncraftable item a vendor sells for some non-coin currency (karma, laurels, …) is obtainable, so it reads
    /// as 0 coin rather than unknown. Only a genuinely unobtainable item (no trading post, no recipe, and not
    /// vendor-sold for any currency) is unknown.
    /// </summary>
    public decimal? EffectiveCostOrNull => Costs().Known;

    /// <summary>
    /// The cost used to roll a node up into its parent. Unlike <see cref="EffectiveCostOrNull"/> (which is
    /// all-or-nothing — a single unpriced ingredient makes the whole craft unknown), this treats untradeable
    /// or unpriced parts as 0 and <em>sums the rest</em>, so a recipe with one account-bound input still
    /// contributes its tradeable parts instead of collapsing to 0. A fully-priced node still takes the cheaper
    /// of crafting vs. buying; a partially-priced node prefers a real buy order (a true upper bound) and falls
    /// back to the partial craft only when the item can't be bought at all (untradeable).
    /// </summary>
    public decimal EffectiveCost => Costs().Cost;

    /// <summary>
    /// What one of it costs: <see cref="EffectiveCost"/> shared over the count, except that when it's made, the cost
    /// is shared over everything the crafts make. An exchange giving 25 Kralkatite Ore for 75 Eternal Ice Shards makes
    /// one ore cost three shards, not seventy-five.
    /// </summary>
    public decimal EffectiveCostPerUnit
    {
        get
        {
            (decimal cost, _, bool made) = Costs();
            decimal shares = made && OutputItemCount > 0
                ? Math.Ceiling(Count / OutputItemCount) * OutputItemCount
                : Count;
            return shares > 0 ? cost / shares : cost;
        }
    }

    /// <summary>
    /// <see cref="EffectiveCost"/> and <see cref="EffectiveCostOrNull"/> together, in one pass over the tree. Each
    /// needs both of every ingredient's, so working them out separately asked each ingredient twice, and each of
    /// those asked theirs twice again: the work doubled at every level of the tree (a legendary's promotion chains
    /// run deep), which kept the worker's craft-cost runs at a full core for seconds.
    /// </summary>
    private (decimal Cost, decimal? Known, bool Made) Costs()
    {
        decimal? acquire = CheapestAcquisition();
        if (!IsCraftable)
        {
            // Cheapest buy/vendor coin-equivalent; else 0 when a vendor sells it for a currency we couldn't value
            // (obtainable, just uncosted) or it's earned by playing; else genuinely unknown (account-bound, no
            // acquisition path), which the roll-up counts as 0.
            return (acquire ?? 0m, acquire ?? (IsVendorAcquirable || IsEarned ? 0m : null), false);
        }

        decimal craftSum = 0m; // untradeable/unpriced children contribute 0
        var craftFullyKnown = true;
        foreach (RecipeNode child in Ingredients)
        {
            if (child.IsCurrency)
            {
                craftSum += child.CurrencyValue;
                continue;
            }

            (decimal cost, decimal? known, _) = child.Costs();
            craftSum += cost;
            craftFullyKnown &= known is not null;
        }

        // A known child's cost is the same either way, so a fully known craft is the same sum for both.
        if (craftFullyKnown)
        {
            bool made = acquire is not { } known || craftSum < known;
            decimal cheapest = made ? craftSum : acquire!.Value;
            return (cheapest, cheapest, made);
        }

        // Partially priced: the craft sum is only a lower bound, so prefer a known buy/vendor cost; fall back to the
        // partial craft only when the item can't be bought at all (and then the cost isn't known).
        return (acquire ?? craftSum, acquire, acquire is null);
    }

    /// <summary>
    /// True when this node can be crafted and every ingredient on its cheapest path has a known cost. The
    /// profitable feed drops recipes where this is false, rather than reporting a cost built on a base
    /// item priced at 0.
    /// </summary>
    public bool CraftCostKnown =>
        IsCraftable && Ingredients.Where(child => !child.IsCurrency).All(child => child.EffectiveCostOrNull is not null);
}
