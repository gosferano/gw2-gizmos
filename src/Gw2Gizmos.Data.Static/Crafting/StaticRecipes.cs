namespace Gw2Gizmos.Data.Static.Crafting;

/// <summary>
/// Crafting recipes the GW2 API (<c>/v2/recipes</c>) genuinely doesn't expose — the "Place of Power" combine and
/// the legendary armory's Memories (hand-written below; verified absent from the API), the Mystic Forge recipes
/// scraped from the wiki (<see cref="MysticForgeRecipes"/>), and vendor exchanges: offers that take items (e.g. Gift
/// of Bloodstone Magic for Blood Ruby, Jade Shard and Orrian Pearl), which work like a recipe
/// (<see cref="VendorItems"/>), and opening a container that holds exactly one item (<see cref="ContainerContents"/>).
/// The engine consults these only when an item has no API recipe, so a
/// forge-only intermediate is priced from its tradeable inputs instead of dropping to 0. (Time-gated ascended
/// mats like Lump of Mithrillium are <em>in</em> the API, so they're not duplicated here.)
/// </summary>
public static class StaticRecipes
{
    /// <summary>Recipes keyed by output item id for the engine's "no API recipe?" fallback. An output can have
    /// several forge variants (e.g. the 1- and 10-forge Mystic Clover recipes); all usable ones are kept so the
    /// engine can price each and take the cheapest with real prices, rather than guessing a variant here. A
    /// hand-written craft, where present, is the sole recipe for its output.</summary>
    public static readonly IReadOnlyDictionary<int, IReadOnlyList<StaticRecipe>> ByOutputItemId = Build();

    /// <summary>Every curated recipe, flattened across outputs.</summary>
    public static readonly IReadOnlyList<StaticRecipe> All = ByOutputItemId.Values.SelectMany(recipes => recipes).ToList();

    private static IReadOnlyDictionary<int, IReadOnlyList<StaticRecipe>> Build()
    {
        // Hand-curated recipes the API truly lacks. Charged Quartz Crystal is combined at a Place of Power
        // (a map interaction, not a discipline recipe), so /v2/recipes/search?output=43772 returns nothing.
        var byOutput = new Dictionary<int, IReadOnlyList<StaticRecipe>>
        {
            [43772] = [Recipe(43772, Ingredient(43773, 25))], // Charged Quartz Crystal — 25 Quartz Crystal
            // Adding a legendary to the legendary armory grants its Memory, which Eternity's second forge recipe
            // takes in place of the legendary itself: a Memory costs what its legendary does.
            [95081] = [ArmoryMemory(95081, 30703)], // Memory of Sunrise — Sunrise
            [95086] = [ArmoryMemory(95086, 30704)], // Memory of Twilight — Twilight
        };

        HashSet<int> curated = byOutput.Keys.ToHashSet();

        // Mystic Forge recipes from the embedded wiki scrape: keep every usable variant per output (see IsUsable),
        // never overriding a hand-curated recipe above. The engine compares variants by real cost and picks the
        // cheapest, so no variant is preferred here.
        foreach (var group in MysticForgeRecipes.All
                     .Where(IsUsable)
                     .GroupBy(recipe => recipe.OutputId!.Value))
        {
            if (byOutput.ContainsKey(group.Key))
            {
                continue;
            }

            byOutput[group.Key] = group.Select(ToStaticRecipe).ToList();
        }

        // Vendor exchanges: an offer paid only in items is a recipe (its items in, the item out), so the item gets a
        // craft tree and is costed from what it's exchanged for; so is opening a container for what it holds. Added
        // alongside any forge recipes (the engine takes the cheapest), never to a hand-curated output.
        foreach (var group in Exchanges().Concat(Openings()).GroupBy(recipe => recipe.OutputItemId))
        {
            if (curated.Contains(group.Key))
            {
                continue;
            }

            byOutput[group.Key] = byOutput.TryGetValue(group.Key, out IReadOnlyList<StaticRecipe>? forge)
                ? [.. forge, .. group]
                : group.ToList();
        }

        return byOutput;
    }

    /// <summary>
    /// Every vendor offer that takes items, maybe with coin or account currencies beside them (e.g. Miyani's Gift of
    /// Bloodstone Magic for Blood Rubies, Jade Shards and Orrian Pearls, or a Discounted Shard of Lowland Shore for an
    /// Amalgamated Gemstone, a Curious Lowland Honeycomb and karma), as a recipe labelled with the vendor. Its items
    /// are then costed like any ingredient, crafted or bought. An offer that takes the item it gives isn't a way to get
    /// it, so it's left out; so are repeats of the same exchange from another vendor, and an offer with a part that's
    /// neither an item nor a known currency (an unresolved name).
    /// </summary>
    private static IEnumerable<StaticRecipe> Exchanges() =>
        VendorItems.All
            .Where(item => item.GameId is not null)
            .SelectMany(item => item.Offers.Select(offer => (OutputId: item.GameId!.Value, Offer: offer)))
            // A purchase cap (once a day, once a week) still makes a way to get it, often the cheapest; an offer
            // only there during a festival doesn't.
            .Where(pair => pair.Offer.Quantity > 0
                && !pair.Offer.IsFestivalOnly
                && pair.Offer.Cost.Any(IsItem)
                && pair.Offer.Cost.All(cost => cost.Value > 0 && (IsItem(cost) || cost.CurrencyId is > 0))
                && pair.Offer.Cost.All(cost => cost.ItemId != pair.OutputId))
            .DistinctBy(pair => (pair.OutputId, pair.Offer.Quantity, string.Join('+', pair.Offer.Cost
                .Select(cost => $"{cost.Value}x{cost.ItemId}/{cost.CurrencyId}").Order(StringComparer.Ordinal))))
            .Select(pair => new StaticRecipe
            {
                OutputItemId = pair.OutputId,
                OutputItemCount = pair.Offer.Quantity,
                // Shown as "(from Miyani)" in the craft tree. The wiki also models a choice chest as a vendor (you
                // pick an item from it), which reads right the same way: "(from Amnytas: Commander's Choice Chest)".
                Method = pair.Offer.Vendor,
                Kind = StaticRecipeKind.Exchange,
                Ingredients = pair.Offer.Cost
                    .Where(IsItem)
                    .Select(cost => new StaticIngredient { ItemId = cost.ItemId!.Value, Count = cost.Value })
                    .ToList(),
                Currencies = pair.Offer.Cost
                    .Where(cost => !IsItem(cost))
                    .Select(cost => new StaticCurrency
                    {
                        CurrencyId = cost.CurrencyId!.Value, Name = cost.Currency, Amount = cost.Value,
                    })
                    .ToList(),
            });

    // An item paid as a currency (ectoplasm, a token). Some account currencies also have a same-named item id (Spirit
    // Shard); the currency wins.
    private static bool IsItem(CostComponent cost) => cost.ItemId is > 0 && cost.CurrencyId is null;

    /// <summary>Opening a container that holds exactly one item, guaranteed, as a recipe: the container in, what it
    /// holds out (e.g. a Discounted Shard of Lowland Shore, for a Shard of Lowland Shore).</summary>
    private static IEnumerable<StaticRecipe> Openings() =>
        ContainerContents.All
            .Where(content => content.ItemId != content.ContainerId)
            .Select(content => new StaticRecipe
            {
                OutputItemId = content.ItemId,
                OutputItemCount = content.Quantity,
                Method = "opening a container",
                Kind = StaticRecipeKind.Opening,
                Ingredients = [new StaticIngredient { ItemId = content.ContainerId, Count = 1 }],
            });

    private static StaticRecipe ToStaticRecipe(MysticForgeRecipe recipe) => new()
    {
        OutputItemId = recipe.OutputId!.Value,
        // Expected (average) yield, kept exact (not rounded) — material promotions produce a random range and
        // chance-based recipes only sometimes succeed, so the per-output cost is the ingredient cost divided by
        // this average count produced, not by 1.
        OutputItemCount = (decimal)recipe.ExpectedOutputCount,
        Ingredients = recipe.Ingredients
            .Select(ingredient => new StaticIngredient { ItemId = ingredient.Id!.Value, Count = ingredient.Count })
            .ToList(),
    };

    /// <summary>
    /// Whether a scraped forge recipe can be used to price its output. Requires every name to have resolved to a
    /// game item id (the engine prices each ingredient as an item). A self-referential recipe — the output is
    /// also an ingredient, i.e. a material promotion that seeds the forge with some of the target tier — is only
    /// usable when it yields strictly more than that catalyst; a net-zero recipe (e.g. 1 Rurik's Engagement Ring
    /// → 1 Rurik's Engagement Ring) is circular and prices to nonsense, so it's dropped.
    /// </summary>
    private static bool IsUsable(MysticForgeRecipe recipe)
    {
        if (recipe.OutputId is not { } outputId
            || recipe.Ingredients.Count == 0
            || recipe.Ingredients.Any(ingredient => ingredient.Id is null))
        {
            return false;
        }

        // A minipet is never a sensible crafting input for a non-mini output — the wiki lists oddball forge
        // recipes like "Obsidian Shard from a Mini Risen Priest of Balthazar" that price commodity materials by
        // sacrificing collectibles. Mini-combine recipes that *produce* a mini are legitimate and kept.
        if (!IsMini(recipe.Output) && recipe.Ingredients.Any(ingredient => IsMini(ingredient.Name)))
        {
            return false;
        }

        int catalyst = recipe.Ingredients
            .Where(ingredient => ingredient.Id == outputId)
            .Sum(ingredient => ingredient.Count);
        return catalyst == 0 || recipe.ExpectedOutputCount > catalyst;
    }

    private static bool IsMini(string name) =>
        name.StartsWith("Mini ", StringComparison.Ordinal) || name.StartsWith("Miniature ", StringComparison.Ordinal);

    private static StaticRecipe Recipe(int output, params StaticIngredient[] ingredients) =>
        new() { OutputItemId = output, Ingredients = ingredients };

    private static StaticRecipe ArmoryMemory(int memory, int legendary) =>
        new() { OutputItemId = memory, Ingredients = [Ingredient(legendary, 1)], Method = "the legendary armory" };

    private static StaticIngredient Ingredient(int itemId, int count) =>
        new() { ItemId = itemId, Count = count };
}
