using System.IO.Compression;
using System.Text.Json;

namespace Gw2Gizmos.Data.Static.Crafting;

/// <summary>
/// Vendor-sold containers that hold exactly one item, guaranteed — e.g. a Discounted Shard of Lowland Shore holds one
/// Shard of Lowland Shore. The GW2 API doesn't say what a container holds, so it's scraped from the wiki (see
/// <c>tools/Gw2Gizmos.Wiki.DataScraper</c>, <c>containers</c> mode) and embedded
/// (<c>Crafting/Data/container-contents.json.gz</c>). Opening one works like a recipe (see
/// <see cref="StaticRecipes"/>).
/// </summary>
public static class ContainerContents
{
    public static readonly IReadOnlyList<ContainerContent> All = Load();

    private static IReadOnlyList<ContainerContent> Load()
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        using Stream compressed = EmbeddedData.Open("container-contents.json.gz");
        using var json = new GZipStream(compressed, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Catalog>(json, options)?.Containers ?? [];
    }

    private sealed record Catalog
    {
        public IReadOnlyList<ContainerContent> Containers { get; init; } = [];
    }
}

/// <summary>A container (<see cref="ContainerId"/>) that, opened, gives <see cref="Quantity"/> of
/// <see cref="ItemId"/>.</summary>
public sealed record ContainerContent
{
    public int ContainerId { get; init; }

    public string Container { get; init; } = "";

    public int ItemId { get; init; }

    public string Item { get; init; } = "";

    public int Quantity { get; init; } = 1;
}
