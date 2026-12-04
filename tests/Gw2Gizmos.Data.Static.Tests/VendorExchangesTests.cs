using Gw2Gizmos.Data.Static.Crafting;

namespace Gw2Gizmos.Data.Static.Tests;

/// <summary>
/// A vendor offer paid only in items works like a recipe: the item gets one, labelled with the vendor, from the
/// items it's exchanged for.
/// </summary>
public sealed class VendorExchangesTests
{
    private const int GiftOfBloodstoneMagic = 81815;

    private static IEnumerable<StaticRecipe> Exchanges =>
        StaticRecipes.All.Where(recipe => recipe.Method is not null && recipe.Method != "the legendary armory");

    [Fact]
    public void An_item_sold_only_for_items_gets_an_exchange_recipe()
    {
        StaticRecipe gift = Assert.Single(
            StaticRecipes.ByOutputItemId[GiftOfBloodstoneMagic], recipe => recipe.Method is not null);

        Assert.Equal(3, gift.Ingredients.Count);
        Assert.All(gift.Ingredients, ingredient => Assert.Equal(250, ingredient.Count));
    }

    [Fact]
    public void An_offer_only_there_during_a_festival_is_not_an_exchange()
    {
        // New Year Rewards gives one for 10 Exotic Essence of Luck, but only during Lunar New Year.
        const int MysticClover = 19675;
        Assert.DoesNotContain(
            StaticRecipes.ByOutputItemId[MysticClover], recipe => recipe.Method == "New Year Rewards");
    }

    [Fact]
    public void An_offer_with_any_other_requirement_is_an_exchange()
    {
        // Lyhr's, for a Lesser Vision Crystal, once the Astral Bearing achievement is done.
        const int ArcanumOfAstralBearing = 100524;
        Assert.Contains(StaticRecipes.ByOutputItemId[ArcanumOfAstralBearing], recipe => recipe.Method == "Lyhr");
    }

    [Fact]
    public void No_exchange_takes_the_item_it_gives()
    {
        Assert.All(Exchanges, recipe =>
            Assert.DoesNotContain(recipe.Ingredients, ingredient => ingredient.ItemId == recipe.OutputItemId));
    }
}
