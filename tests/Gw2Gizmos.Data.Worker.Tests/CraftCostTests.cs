using Gw2Gizmos.Data.EntityFramework;
using Gw2Gizmos.Data.EntityFramework.Entities.Accounts;
using Gw2Gizmos.Data.EntityFramework.Entities.Achievements;
using Gw2Gizmos.Data.EntityFramework.Entities.Commerce;
using Gw2Gizmos.Data.EntityFramework.Entities.Items;
using Gw2Gizmos.Data.EntityFramework.Entities.Recipes;
using Gw2Gizmos.Data.Worker.Updaters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Gw2Gizmos.RecipeFinder;
using Gw2Gizmos.RecipeFinder.Model;

namespace Gw2Gizmos.Data.Worker.Tests;

/// <summary>
/// Craft costs from the recipe engine over the embedded Mystic Forge recipes: which recipe variant prices an item,
/// and how items without a trading-post price are acquired.
/// </summary>
public sealed class CraftCostTests : IDisposable
{
    private const int Eternity = 30689;
    private const int Sunrise = 30703;
    private const int Twilight = 30704;
    private const int CrystallineDust = 24277;
    private const int PhilosophersStone = 20796;
    private const int MemoryOfSunrise = 95081;

    private readonly WorkerDbFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private void Seed(params (int ItemId, int Sell)[] prices)
    {
        using Gw2GizmosDbContext db = _fixture.NewContext();
        foreach ((int itemId, int sell) in prices)
        {
            db.Items.Add(
                new Item { Id = itemId, ChatLink = "", Name = $"Item {itemId}", Type = "Trophy", Rarity = "Basic" }
            );
            db.PriceSnapshots.Add(
                new PriceSnapshot { ItemId = itemId, TimestampUtc = DateTimeOffset.UtcNow, Buy = sell - 1, Sell = sell }
            );
        }

        db.SaveChanges();
    }

    private async Task<RecipeNode> TreeOf(int itemId, string? accountId = null)
    {
        await using Gw2GizmosDbContext db = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(db, RecipeFinder.Configuration.Default, accountId);
        return await builder.BuildTreeAsync(itemId, CancellationToken.None);
    }

    [Fact]
    public async Task Eternity_is_priced_from_the_recipe_whose_ingredients_can_all_be_acquired()
    {
        // Eternity's other forge recipe takes Memory of Sunrise/Twilight, which have no price: counted as 0 it
        // looked cheapest (dust and stones only).
        Seed((Sunrise, 20_000_000), (Twilight, 25_000_000), (CrystallineDust, 300), (PhilosophersStone, 1_000));

        RecipeNode eternity = await TreeOf(Eternity);

        Assert.Contains(eternity.Ingredients, ingredient => ingredient.ItemId == Sunrise);
        Assert.Contains(eternity.Ingredients, ingredient => ingredient.ItemId == Twilight);
        Assert.True(eternity.CraftCostKnown);
        Assert.True(eternity.CraftingCost >= 45_000_000);
    }

    [Fact]
    public async Task A_vendor_offer_listed_with_its_cost_in_another_order_shows_once()
    {
        // The vendor data lists item 98079 for 1000 Research Note + 250 Magnetite Shard, and again with the two the
        // other way round.
        RecipeNode node = await TreeOf(98079);

        VendorOffer offer = Assert.Single(node.VendorOffers);
        Assert.Equal(
            ["1000 Research Note", "250 Magnetite Shard"],
            offer.Cost.Select(cost => $"{cost.Amount} {cost.Currency}").Order(StringComparer.Ordinal)
        );
    }

    [Fact]
    public async Task A_recipes_currency_stays_a_currency_when_the_tree_is_reused()
    {
        // Made-up items: Jade costs 2 of a tradeable piece and 30 Research Notes (currency 61, an id an item has
        // too); Recycler takes a Jade. Built in one go, as the worker builds every tree, the Recycler reuses the
        // Jade tree built first.
        const int Jade = 9_300_001, Recycler = 9_300_002, JadePiece = 9_300_010;
        Seed((JadePiece, 100), (Jade, 10_000));
        using (Gw2GizmosDbContext db = _fixture.NewContext())
        {
            db.Recipes.Add(Recipe(1, Jade, ("Item", JadePiece, 2), ("Currency", 61, 30)));
            db.Recipes.Add(Recipe(2, Recycler, ("Item", Jade, 1)));
            db.SaveChanges();
        }

        await using Gw2GizmosDbContext context = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(context, RecipeFinder.Configuration.Default, null);
        await builder.BuildTreeAsync(Jade, CancellationToken.None);
        RecipeNode recycler = await builder.BuildTreeAsync(Recycler, CancellationToken.None);

        // Crafted from the pieces (the notes are a currency, left out), not bought at the Jade's trading post price.
        RecipeNode jade = Assert.Single(recycler.Ingredients);
        Assert.Equal(200m, jade.EffectiveCostOrNull);
    }

    private static Recipe Recipe(int id, int output, params (string Type, int Id, int Count)[] ingredients) =>
        new()
        {
            Id = id,
            Type = "Refinement",
            OutputItemId = output,
            OutputItemCount = 1,
            ChatLink = "",
            Ingredients = ingredients
                .Select(i => new RecipeIngredient { Id = i.Id, Type = i.Type, Count = i.Count, RecipeId = id })
                .ToList(),
        };

    [Fact]
    public async Task A_memory_from_the_legendary_armory_costs_what_its_legendary_does()
    {
        Seed((Sunrise, 20_000_000));

        RecipeNode memory = await TreeOf(MemoryOfSunrise);

        Assert.Equal("the legendary armory", memory.AcquiredVia);
        Assert.Equal(Sunrise, Assert.Single(memory.Ingredients).ItemId);
        Assert.Equal(20_000_000m, memory.EffectiveCostOrNull);
    }

    [Fact]
    public async Task Items_earned_by_playing_count_as_obtainable_for_no_coin()
    {
        const int GiftOfMastery = 19674, GiftOfExploration = 19677, GiftOfBattle = 19678;

        RecipeNode gift = await TreeOf(GiftOfMastery);

        RecipeNode exploration = gift.Ingredients.Single(ingredient => ingredient.ItemId == GiftOfExploration);
        RecipeNode battle = gift.Ingredients.Single(ingredient => ingredient.ItemId == GiftOfBattle);
        Assert.Equal("world completion", exploration.AcquiredVia);
        Assert.Equal("a WvW reward track", battle.AcquiredVia);
        Assert.Equal(0m, exploration.EffectiveCostOrNull);
        Assert.Equal(0m, battle.EffectiveCostOrNull);
    }

    [Fact]
    public async Task An_earned_item_costs_nothing_even_with_a_recipe_that_only_exchanges_it()
    {
        // Pile of Bloodstone Dust's only recipe is the Mystic Forge turning a brick and a pile of it back into dust.
        RecipeNode dust = await TreeOf(46731);

        Assert.Equal("world boss and meta chests", dust.AcquiredVia);
        Assert.Equal(0m, dust.EffectiveCostOrNull);
    }

    // Made-up ids no vendor, recipe or trading post knows: a reward only an achievement gives, and its collection's
    // pieces.
    private const int Reward = 9_200_001, Piece = 9_200_010, CheapPiece = 9_200_011;

    private void SeedAchievement(int id, string name, int reward, params int[] pieces) =>
        SeedAchievement(id, name, "ItemSet", reward, pieces);

    private void SeedAchievement(int id, string name, string type, int reward, params int[] pieces)
    {
        using Gw2GizmosDbContext db = _fixture.NewContext();
        db.Achievements.Add(new Achievement
        {
            Id = id,
            Name = name,
            Type = type,
            Bits = pieces.Select(p => new AchievementBit { Type = "Item", Id = p })
                .Append(new AchievementBit { Type = "Skin", Id = 1 })
                .ToList(),
            Rewards = [new AchievementReward { Type = "Item", Id = reward, Count = 1 }],
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task An_item_only_an_achievement_gives_costs_its_collections_pieces()
    {
        Seed((Piece, 1_000), (CheapPiece, 300));
        SeedAchievement(1, "Collector", Reward, Piece, CheapPiece, Piece + 50);

        RecipeNode reward = await TreeOf(Reward);

        Assert.Equal("the Collector achievement", reward.AcquiredVia);
        Assert.Equal([Piece, CheapPiece, Piece + 50], reward.Ingredients.Select(i => i.ItemId));
        Assert.Equal(1_300m, reward.CraftingCost); // the unpriced third piece counts as 0, the skin not at all
        Assert.False(reward.CraftCostKnown);
    }

    [Fact]
    public async Task A_completed_collection_stays_a_source_labelled_completed()
    {
        Seed((Piece, 1_000));
        SeedAchievement(1, "Collector", Reward, Piece);
        using (Gw2GizmosDbContext db = _fixture.NewContext())
        {
            db.AccountAchievements.Add(new AccountAchievement { AccountId = "acc", AchievementId = 1, Done = true });
            db.SaveChanges();
        }

        RecipeNode forOthers = await TreeOf(Reward);
        RecipeNode forTheAccount = await TreeOf(Reward, accountId: "acc");

        Assert.Equal(("the Collector achievement", 1_000m), (forOthers.AcquiredVia, forOthers.EffectiveCostOrNull));
        Assert.Equal(
            ("the Collector achievement, completed", 1_000m),
            (forTheAccount.AcquiredVia, forTheAccount.EffectiveCostOrNull)
        );
    }

    [Fact]
    public async Task An_item_with_another_way_to_get_it_is_never_priced_from_an_achievement()
    {
        Seed((Reward, 50), (Piece, 1_000));
        SeedAchievement(1, "Collector", Reward, Piece);

        RecipeNode reward = await TreeOf(Reward);

        Assert.Null(reward.AcquiredVia);
        Assert.Empty(reward.Ingredients);
        Assert.Equal(50m, reward.EffectiveCostOrNull);
    }

    [Fact]
    public async Task Only_a_collection_counts_as_a_source()
    {
        // A story achievement that hands out a gathered material (as Living World's do Pile of Silky Sand) isn't how
        // it's got.
        SeedAchievement(1, "Return to The Mystery Cave", "Default", Reward);

        RecipeNode reward = await TreeOf(Reward);

        Assert.Null(reward.AcquiredVia);
        Assert.Null(reward.EffectiveCostOrNull);
    }

    [Fact]
    public async Task A_collection_piece_the_API_does_not_list_has_its_shipped_name()
    {
        const int EirsAdvice = 76585; // Bolt I: The Experimental Sword's journal, not in /v2/items
        SeedAchievement(1, "Collector", Reward, EirsAdvice);

        RecipeNode reward = await TreeOf(Reward);

        Assert.Equal("Eir's Advice", Assert.Single(reward.Ingredients).ItemName);
    }

    [Fact]
    public async Task The_cheapest_achievement_giving_an_item_wins()
    {
        Seed((Piece, 1_000), (CheapPiece, 300));
        SeedAchievement(1, "Dear", Reward, Piece);
        SeedAchievement(2, "Cheap", Reward, CheapPiece);

        RecipeNode reward = await TreeOf(Reward);

        Assert.Equal(("the Cheap achievement", 300m), (reward.AcquiredVia, reward.CraftingCost));
    }

    [Fact]
    public async Task A_direct_ingredient_that_cannot_be_acquired_counts_as_nothing_in_the_cached_craft_cost()
    {
        // Made-up ids no vendor sells: 9_000_001 and 9_000_002 are crafted from a priced material, the second also
        // from one that can't be acquired (no price, recipe or vendor), as a precursor takes collection items.
        const int Priced = 9_000_010, Unobtainable = 9_000_011;
        Seed((Priced, 500));
        using (Gw2GizmosDbContext db = _fixture.NewContext())
        {
            db.Recipes.AddRange(
                CraftOf(9_000_001, (Priced, 2)),
                CraftOf(9_000_002, (Priced, 2), (Unobtainable, 1))
            );
            db.SaveChanges();
        }

        await using (Gw2GizmosDbContext db = _fixture.NewContext())
        {
            var updater = new ItemCraftCostUpdater(db, NullLogger<ItemCraftCostUpdater>.Instance);
            await updater.UpdateCraftCosts(CancellationToken.None);
        }

        Dictionary<int, double> cached = _fixture
            .NewContext()
            .ItemCraftCosts.AsNoTracking()
            .ToDictionary(cost => cost.ItemId, cost => cost.CraftingCost);
        Assert.Equal(1_000, cached[9_000_001]);
        Assert.Equal(1_000, cached[9_000_002]);
    }

    // Made-up ids for recipe loops, like the Mists Essences': a Shard made from Globs, Globs downgraded from a
    // Shard or made from Vials, Vials downgraded from a Glob. None can be bought; the extra material can.
    private const int Shard = 9_400_001, Glob = 9_400_002, Vial = 9_400_003, Extra = 9_400_010;

    private void SeedLoop()
    {
        Seed((Extra, 100));
        using Gw2GizmosDbContext db = _fixture.NewContext();
        db.Recipes.AddRange(
            CraftOf(Shard, 1, (Glob, 5), (Extra, 1)),
            CraftOf(Glob, 3, (Shard, 1), (Extra, 1)),
            CraftOf(Glob, 1, (Vial, 5), (Extra, 1)),
            CraftOf(Vial, 3, (Glob, 1), (Extra, 1))
        );
        db.SaveChanges();
    }

    [Fact]
    public async Task An_item_every_recipe_of_which_comes_back_to_it_has_no_craft_cost()
    {
        // Globs priced by downgrading a Shard would make the Shard from Shards.
        SeedLoop();

        RecipeNode shard = await TreeOf(Shard);

        Assert.Empty(shard.Ingredients);
        Assert.Null(shard.EffectiveCostOrNull);
    }

    [Fact]
    public async Task A_tree_built_first_is_not_reused_where_it_would_price_an_item_from_itself()
    {
        // The Shard can be bought here. Built on their own, Globs are downgraded from a bought Shard; reused in the
        // Shard's tree, that would price the Shard from Shards, so it's bought instead.
        SeedLoop();
        Seed((Shard, 1_000));

        await using Gw2GizmosDbContext context = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(context, RecipeFinder.Configuration.Default, null);
        RecipeNode glob = await builder.BuildTreeAsync(Glob, CancellationToken.None);
        RecipeNode shard = await builder.BuildTreeAsync(Shard, CancellationToken.None);

        Assert.Equal([Shard, Extra], glob.Ingredients.Select(i => i.ItemId).Order());
        Assert.Equal(1_100m / 3, glob.CraftingCostPerUnit);
        Assert.Empty(shard.Ingredients);
        Assert.Equal(1_000m, shard.EffectiveCostOrNull);
    }

    [Fact]
    public async Task A_promotion_taking_a_copy_of_what_it_makes_is_still_a_recipe()
    {
        // Made-up ids: 10 of a material from 50 of the tier below and one of itself, as material promotions go.
        const int Promoted = 9_500_001, Lower = 9_500_010;
        Seed((Promoted, 2_000), (Lower, 10));
        using (Gw2GizmosDbContext db = _fixture.NewContext())
        {
            db.Recipes.Add(CraftOf(Promoted, 10, (Lower, 50), (Promoted, 1)));
            db.SaveChanges();
        }

        RecipeNode promoted = await TreeOf(Promoted);

        Assert.Equal([Promoted, Lower], promoted.Ingredients.Select(i => i.ItemId).Order());
        Assert.Equal(250m, promoted.CraftingCostPerUnit);
    }

    [Fact]
    public async Task Counting_only_coin_a_mystic_clover_costs_its_cheapest_money_offer()
    {
        // Every vendor offer for one takes an account currency too (Fractal Relics, Spirit Shards, …), counted as
        // nothing; the cheapest in money is 2 Mystic Coins and 2 Globs of Ectoplasm. The Wizard's Vault's, for Astral
        // Acclaim alone, doesn't make it free.
        const int MysticClover = 19675, MysticCoin = 19976, Ectoplasm = 19721;
        Seed((MysticCoin, 20_000), (Ectoplasm, 1_600));

        await using Gw2GizmosDbContext db = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(db, RecipeFinder.Configuration.CoinOnly, null);
        RecipeNode clover = await builder.BuildTreeAsync(MysticClover, CancellationToken.None);

        Assert.Equal(43_200m, clover.EffectiveCostOrNull);
    }

    [Fact]
    public async Task A_shard_is_had_cheaper_by_opening_a_discounted_one()
    {
        // The weekly Discounted Shard of Lowland Shore, for an Amalgamated Gemstone, a Curious Lowland Honeycomb and
        // karma, holds one shard: opening it is cheaper than the trading post's.
        const int ShardOfLowlandShore = 102569, AmalgamatedGemstone = 68063;
        Seed((ShardOfLowlandShore, 18_500), (AmalgamatedGemstone, 10_000));
        // What the gemstone is forged from (dust, crests, orbs, …), priced, so the forge doesn't read as free.
        Seed(Gw2Gizmos.Data.Static.Crafting.StaticRecipes.ByOutputItemId[AmalgamatedGemstone]
            .SelectMany(recipe => recipe.Ingredients)
            .Select(ingredient => ingredient.ItemId)
            .Distinct()
            .Select(id => (id, 2_000))
            .ToArray());

        await using Gw2GizmosDbContext db = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(db, RecipeFinder.Configuration.CoinOnly, null);
        RecipeNode shard = await builder.BuildTreeAsync(ShardOfLowlandShore, CancellationToken.None);

        Assert.Equal("opening a container", shard.AcquiredVia);
        Assert.True(shard.EffectiveCost < 18_500m);
        // Labelled for what they are, and the discounted shard's vendor offer isn't also its "buy" price: it's the
        // exchange below it.
        RecipeNode discounted = Assert.Single(shard.Ingredients);
        Assert.Equal(("open", "exchange"), (shard.CraftLabel, discounted.CraftLabel));
        Assert.Empty(discounted.VendorOffers);
    }

    [Fact]
    public async Task An_exchange_with_a_part_of_unknown_cost_still_counts_what_it_can()
    {
        // Dugan gives Strife Unending for three gifts. Gift of the Warclaw is an achievement's reward, of no known
        // cost; Gift of the Mist Warrior takes 25 Piles of Recycled Siege Equipment, among others. The legendary costs
        // what can be priced, as a craft with such a part does, not nothing.
        const int StrifeUnending = 109012, RecycledSiege = 103913;
        Seed((RecycledSiege, 2_000));

        await using Gw2GizmosDbContext db = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(db, RecipeFinder.Configuration.CoinOnly, null);
        RecipeNode strife = await builder.BuildTreeAsync(StrifeUnending, CancellationToken.None);

        Assert.Equal("Dugan", strife.AcquiredVia);
        Assert.True(strife.EffectiveCost >= 25 * 2_000m);
    }

    [Fact]
    public async Task An_exchange_taking_an_item_of_any_stats_is_priced()
    {
        // Dugan's Gift of the Mistwalker takes a Mistwalker Infusion of any stats, a name with eight ids and none of its
        // own; the catalog has one of them stand for it, so the exchange counts the infusion.
        const int GiftOfTheMistwalker = 109618, MistwalkerInfusion = 99784;
        Seed((MistwalkerInfusion, 10_000));

        await using Gw2GizmosDbContext db = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(db, RecipeFinder.Configuration.CoinOnly, null);
        RecipeNode gift = await builder.BuildTreeAsync(GiftOfTheMistwalker, CancellationToken.None);

        Assert.Equal("Dugan", gift.AcquiredVia);
        Assert.True(gift.EffectiveCost >= 10_000m - 1);
    }

    [Fact]
    public async Task An_offer_only_there_during_a_festival_does_not_price_an_item()
    {
        // A Wintersday trader gives 5 Eitrite Ingots for a Snow Diamond; out of Wintersday that's no price for them.
        const int EitriteIngot = 92317, SnowDiamond = 86627;
        Seed((SnowDiamond, 165_000));

        await using Gw2GizmosDbContext db = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(db, RecipeFinder.Configuration.CoinOnly, null);
        RecipeNode ingot = await builder.BuildTreeAsync(EitriteIngot, CancellationToken.None);

        Assert.Empty(ingot.VendorOffers);
        Assert.Null(ingot.VendorCoinCostPerUnit);
    }

    [Fact]
    public async Task A_material_traded_for_tokens_worth_nothing_is_bought_instead()
    {
        // A Kodan Landspeaker gives Lowland Pine Logs for Curious Mursaat Ruin Shards, which cost no coin: the logs
        // aren't free, they cost what the trading post asks.
        const int LowlandPineLog = 102503;
        Seed((LowlandPineLog, 46));

        await using Gw2GizmosDbContext db = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(db, RecipeFinder.Configuration.CoinOnly, null);
        RecipeNode log = await builder.BuildTreeAsync(LowlandPineLog, CancellationToken.None);

        Assert.Equal(46m, log.EffectiveCostOrNull);
    }

    [Fact]
    public async Task A_gift_a_vendor_takes_back_with_ectoplasm_costs_its_parts_too()
    {
        // Ward Crafter Lucirae gives a Gift of Janthir Wilds for its four parts and 5 Globs of Ectoplasm: the gift
        // costs the parts, not just the ectoplasm.
        const int GiftOfJanthirWilds = 102514, Ectoplasm = 19721;
        Seed((Ectoplasm, 1_600));

        await using Gw2GizmosDbContext db = _fixture.NewContext();
        var builder = new RecipeTreeBuilder(db, RecipeFinder.Configuration.CoinOnly, null);
        RecipeNode gift = await builder.BuildTreeAsync(GiftOfJanthirWilds, CancellationToken.None);

        Assert.NotEqual(5 * 1_600m, gift.EffectiveCost);
    }

    [Fact]
    public async Task Items_held_that_the_trading_post_does_not_buy_get_a_coin_cost()
    {
        // Made-up ids: an untradeable item crafted from 2 of a priced material, and a tradeable one, both held.
        const int Bound = 9_600_001, Tradeable = 9_600_002, Material = 9_600_010;
        Seed((Material, 500), (Tradeable, 2_000));
        using (Gw2GizmosDbContext db = _fixture.NewContext())
        {
            db.Recipes.Add(CraftOf(Bound, (Material, 2)));
            foreach (int itemId in new[] { Bound, Tradeable })
            {
                db.AccountItemObservations.Add(new AccountItemObservation
                {
                    AccountId = "acc",
                    Container = "Bank",
                    ItemId = itemId,
                    Count = 3,
                    ObservedAtUtc = DateTimeOffset.UtcNow,
                });
            }

            db.SaveChanges();
        }

        await using (Gw2GizmosDbContext db = _fixture.NewContext())
        {
            var updater = new ItemCraftCostUpdater(db, NullLogger<ItemCraftCostUpdater>.Instance);
            await updater.UpdateCraftCosts(CancellationToken.None);
        }

        Dictionary<int, double> costs = _fixture.NewContext().ItemCoinCosts.AsNoTracking()
            .ToDictionary(cost => cost.ItemId, cost => cost.Cost);
        Assert.Equal(new Dictionary<int, double> { [Bound] = 1_000 }, costs);
    }

    [Fact]
    public async Task A_part_coin_cannot_buy_counts_as_nothing_in_a_coin_cost()
    {
        // Made-up ids: a held legendary made from 2 of a priced material and an account-bound part (no price, recipe
        // or vendor, like a Legendary Insight), and a held item made only from that part.
        const int Legendary = 9_700_001, OnlyBound = 9_700_002, Material = 9_700_010, BoundPart = 9_700_011;
        Seed((Material, 500));
        using (Gw2GizmosDbContext db = _fixture.NewContext())
        {
            db.Recipes.AddRange(CraftOf(Legendary, (Material, 2), (BoundPart, 25)), CraftOf(OnlyBound, (BoundPart, 1)));
            foreach (int itemId in new[] { Legendary, OnlyBound })
            {
                db.AccountItemObservations.Add(new AccountItemObservation
                {
                    AccountId = "acc",
                    Container = "Bank",
                    ItemId = itemId,
                    Count = 1,
                    ObservedAtUtc = DateTimeOffset.UtcNow,
                });
            }

            db.SaveChanges();
        }

        await using (Gw2GizmosDbContext db = _fixture.NewContext())
        {
            var updater = new ItemCraftCostUpdater(db, NullLogger<ItemCraftCostUpdater>.Instance);
            await updater.UpdateCraftCosts(CancellationToken.None);
        }

        Dictionary<int, double> costs = _fixture.NewContext().ItemCoinCosts.AsNoTracking()
            .ToDictionary(cost => cost.ItemId, cost => cost.Cost);
        Assert.Equal(new Dictionary<int, double> { [Legendary] = 1_000 }, costs);
    }

    private static Recipe CraftOf(int output, params (int ItemId, int Count)[] ingredients) =>
        CraftOf(output, 1, ingredients);

    private static Recipe CraftOf(int output, int outputCount, params (int ItemId, int Count)[] ingredients) =>
        new()
        {
            Type = "Refinement",
            OutputItemId = output,
            OutputItemCount = outputCount,
            ChatLink = "",
            Ingredients = ingredients
                .Select(ingredient =>
                    new RecipeIngredient { Id = ingredient.ItemId, Count = ingredient.Count, Type = "Item" }
                )
                .ToList(),
        };
}
