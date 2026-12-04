using Gw2Gizmos.Data.Static.Crafting;

namespace Gw2Gizmos.Data.Static.Tests;

/// <summary>
/// A vendor-sold container that holds exactly one item works like a recipe for that item: opening it.
/// </summary>
public sealed class ContainerOpeningsTests
{
    [Fact]
    public void A_shard_can_be_had_by_opening_a_discounted_one()
    {
        // The weekly Discounted Shard of Lowland Shore, for an Amalgamated Gemstone, holds one Shard of Lowland Shore.
        const int ShardOfLowlandShore = 102569, DiscountedShardOfLowlandShore = 103991;
        StaticRecipe opening = Assert.Single(
            StaticRecipes.ByOutputItemId[ShardOfLowlandShore], recipe => recipe.Method == "opening a container");

        Assert.Equal(1, opening.OutputItemCount);
        StaticIngredient container = Assert.Single(opening.Ingredients);
        Assert.Equal((DiscountedShardOfLowlandShore, 1), (container.ItemId, container.Count));
    }

    [Fact]
    public void A_container_of_many_gives_them_all()
    {
        const int BloodRuby = 79280, BloodRubyStrongbox = 79161;
        StaticRecipe opening = Assert.Single(
            StaticRecipes.ByOutputItemId[BloodRuby], recipe => recipe.Method == "opening a container");

        Assert.Equal(50, opening.OutputItemCount);
        Assert.Equal(BloodRubyStrongbox, Assert.Single(opening.Ingredients).ItemId);
    }
}
