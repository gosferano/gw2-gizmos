using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

// Scrapes game data the GW2 API doesn't expose from the wiki. Two modes (the vendor pass is separate so it
// runs "cold" — the recipe pass fires enough requests to prime the wiki CDN's burst protection):
//
//   dotnet run --project tools/Gw2Gizmos.Wiki.DataScraper            # Mystic Forge recipes → mystic-forge-recipes.json
//   dotnet run --project tools/Gw2Gizmos.Wiki.DataScraper -- vendors # vendor prices for those recipes' ingredients → vendor-items.json
//   dotnet run --project tools/Gw2Gizmos.Wiki.DataScraper -- containers # vendor-sold containers' contents →
//                                                                          container-contents.json
//   dotnet run --project tools/Gw2Gizmos.Wiki.DataScraper -- forge-ids <recipes.json[.gz]> # fill in the ids of
//                                                 names that share a page ("X (legendary)", "X#item2")
//   dotnet run --project tools/Gw2Gizmos.Wiki.DataScraper -- vendor-ids <vendor-items.json[.gz]> # give the names
//                                                 of an item with several stat versions their stand-in id
//
// Why the wiki: Mystic Forge recipes and vendor buy-prices aren't in the official v2 API, but they're needed
// to value untradeable currencies/items (the forge outputs they make, the vendor cost of recipe ingredients)
// for an honest account-worth calculation. Recipes are parsed from {{recipe|source=Mystic Forge}} wikitext;
// vendor offers come from the structured Semantic MediaWiki [[Sells item::X]] relation.

const string ApiUrl = "https://wiki.guildwars2.com/api.php";
const string ExportUrl = "https://wiki.guildwars2.com/index.php?title=Special:Export";
const string Category = "Category:Mystic Forge recipes";
const string UserAgent =
    "Gw2Gizmos-WikiDataScraper/0.1 (personal account-valuation tool; +https://github.com/gosferano/gw2-gizmos)";

string OfferPageCache = Path.Combine(AppContext.BaseDirectory, "vendor-pages");

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");

// Items a vendor sells, or takes, by a name that has several stat versions, each its own id, and the version that
// stands for them all. The wiki's page for such a name lists the versions but carries no one id, so neither the offer
// selling it nor one taking it in exchange could be priced. Dugan sells the Mistwalker Infusion for the same currencies
// whichever stats are chosen, and his Gift of the Mistwalker exchange "accepts any Mistwalker Infusion stats" (ids
// 99784–99850, by the Mystic Forge stat change table on the infusion's page).
var statVersionIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
{
    ["Mistwalker Infusion"] = 99784,
};

// Vendor mode: read the ingredients of the already-scraped recipes and look up who sells each, for how much.
if (args.Length > 0 && args[0].Equals("vendors", StringComparison.OrdinalIgnoreCase))
{
    await ScrapeVendorsAsync();
    return;
}

// Containers mode: what the vendor-sold containers hold (run after 'vendors'; it reads that catalog).
if (args.Length > 0 && args[0].Equals("containers", StringComparison.OrdinalIgnoreCase))
{
    await ScrapeContainersAsync();
    return;
}

// Vendor-ids mode: give a vendor catalog's names of an item with several stat versions their stand-in id.
if (args.Length > 1 && args[0].Equals("vendor-ids", StringComparison.OrdinalIgnoreCase))
{
    await FillVendorIdsAsync(args[1]);
    return;
}

// Forge-ids mode: fill in a recipe file's ids for names that share a wiki page, without scraping the recipes again.
if (args.Length > 1 && args[0].Equals("forge-ids", StringComparison.OrdinalIgnoreCase))
{
    await FillForgeIdsAsync(args[1]);
    return;
}

// Unlisted-items mode: names for the achievement objective items the API's /v2/items doesn't list.
if (args.Length > 0 && args[0].Equals("unlisted-items", StringComparison.OrdinalIgnoreCase))
{
    await ScrapeUnlistedItemsAsync();
    return;
}

// 1. Enumerate every page in the Mystic Forge recipes category.
List<string> titles = await ListCategoryPagesAsync(Category);
Console.Error.WriteLine($"{titles.Count} page(s) in {Category}.");

// 2. Fetch wikitext in bulk via Special:Export (many pages per request → far fewer hits than the API's
//    per-page content endpoint, which keeps us under the CDN's burst protection) and parse the recipes.
var recipes = new List<Recipe>();
int noTemplatePages = 0;   // page has no {{recipe}} of its own (e.g. it transcludes a /Recipes subpage)
int nonMysticPages = 0;    // page has {{recipe}} blocks but none with source = Mystic Forge
var recipeOpener = new Regex(@"\{\{\s*recipe\s*[|}]", RegexOptions.IgnoreCase);
var nonMysticSamples = new List<string>();
const int Batch = 100;
for (int i = 0; i < titles.Count; i += Batch)
{
    List<string> slice = titles.GetRange(i, Math.Min(Batch, titles.Count - i));
    foreach ((string title, string wikitext) in await FetchWikitextAsync(slice))
    {
        List<Recipe> pageRecipes = ParseMysticForgeRecipes(title, wikitext).ToList();
        recipes.AddRange(pageRecipes);
        if (pageRecipes.Count == 0)
        {
            if (recipeOpener.IsMatch(wikitext))
            {
                nonMysticPages++;
                if (nonMysticSamples.Count < 25)
                {
                    IEnumerable<string> srcs = ExtractTemplates(wikitext, "recipe")
                        .Select(b => ParseTemplateFields(b).GetValueOrDefault("source") ?? "(none)");
                    nonMysticSamples.Add($"{title}: [{string.Join(" | ", srcs)}]");
                }
            }
            else
            {
                noTemplatePages++;
            }
        }
    }

    Console.Error.WriteLine(
        $"  {Math.Min(i + Batch, titles.Count)}/{titles.Count} pages parsed, {recipes.Count} recipe(s) so far…");
    await Task.Delay(600); // be a courteous wiki citizen between requests
}

Console.Error.WriteLine(
    $"Pages with no recipe template of their own (likely transclusions): {noTemplatePages}; "
    + $"pages with recipes but none Mystic Forge: {nonMysticPages}.");
Console.Error.WriteLine("Sample of rejected pages (title: [recipe source values]):");
foreach (string s in nonMysticSamples)
{
    Console.Error.WriteLine($"  {s}");
}

// 3. Resolve each output/ingredient name → GW2 item id (Data.Static keys by id), then enrich the recipes.
List<string> recipeItemNames = recipes
    .SelectMany(r => r.Ingredients.Select(ing => ing.Name).Append(r.Output))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToList();
Console.Error.WriteLine($"Resolving ids for {recipeItemNames.Count} distinct recipe item name(s)…");
Dictionary<string, int> recipeIds = await ResolveIdsAsync(recipeItemNames);
foreach ((string name, int id) in await ResolveVariantIdsAsync(recipeItemNames.Where(n => !recipeIds.ContainsKey(n))))
{
    recipeIds[name] = id;
}

List<Recipe> recipesWithIds = recipes
    .Select(r => r with
    {
        OutputId = recipeIds.TryGetValue(r.Output, out int oid) ? oid : null,
        Ingredients = r.Ingredients
            .Select(ing => ing with { Id = recipeIds.TryGetValue(ing.Name, out int iid) ? iid : null })
            .ToList(),
    })
    .OrderBy(r => r.Output, StringComparer.OrdinalIgnoreCase)
    .ToList();

// 4. Write the artifact next to the binary.
string outPath = Path.Combine(AppContext.BaseDirectory, "mystic-forge-recipes.json");
string json = JsonSerializer.Serialize(
    new
    {
        source = "https://wiki.guildwars2.com",
        category = Category,
        count = recipesWithIds.Count,
        recipes = recipesWithIds,
    },
    new JsonSerializerOptions { WriteIndented = true });
await File.WriteAllTextAsync(outPath, json);
Console.Error.WriteLine($"Wrote {recipesWithIds.Count} recipe(s) to {outPath}");
Console.Error.WriteLine("Next: 'dotnet run -- vendors' to scrape vendor prices for these recipes' ingredients.");

// --- helpers ---

// Containers mode entry point. Some vendors sell an item inside a container, e.g. a Discounted Shard of Lowland Shore
// (for an Amalgamated Gemstone, once a week) that holds one Shard of Lowland Shore; opening it is the cheap way to the
// shard. Of the items in the vendor catalog, /v2/items says which are containers, and the wiki's SMW says what each
// holds. Only a container that holds exactly one thing, guaranteed, is kept: opening it is then as good as a recipe.
async Task ScrapeContainersAsync()
{
    const string Gw2Api = "https://api.guildwars2.com/v2";
    string vendorPath = Path.Combine(AppContext.BaseDirectory, "vendor-items.json");
    if (!File.Exists(vendorPath))
    {
        Console.Error.WriteLine($"No {vendorPath}; run 'vendors' first.");
        Environment.ExitCode = 1;
        return;
    }

    var names = new Dictionary<int, string>();
    using (JsonDocument catalog = JsonDocument.Parse(await File.ReadAllTextAsync(vendorPath)))
    {
        foreach (JsonElement item in catalog.RootElement.GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("GameId").ValueKind == JsonValueKind.Number)
            {
                names[item.GetProperty("GameId").GetInt32()] = item.GetProperty("Item").GetString()!;
            }
        }
    }

    using var api = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    api.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    var containers = new SortedDictionary<string, int>(StringComparer.Ordinal);
    foreach (int[] chunk in names.Keys.Order().Chunk(200))
    {
        using HttpResponseMessage response = await api.GetAsync($"{Gw2Api}/items?ids={string.Join(',', chunk)}");
        using JsonDocument page = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (page.RootElement.ValueKind != JsonValueKind.Array)
        {
            continue;
        }

        foreach (JsonElement item in page.RootElement.EnumerateArray())
        {
            int id = item.GetProperty("id").GetInt32();
            if (item.GetProperty("type").GetString() == "Container"
                && names[id].IndexOfAny(['|', '[', ']', '{', '}', '=', '#', '<', '>']) < 0)
            {
                containers[names[id]] = id;
            }
        }
    }

    Console.Error.WriteLine($"{names.Count} vendor-sold item(s), {containers.Count} of them containers.");

    // Every content row of each container, a few containers per query (the wiki caps an OR's depth).
    var contents = new Dictionary<string, List<(string Item, int? ItemId, string? Chance, int Quantity)>>(
        StringComparer.Ordinal);
    List<string> containerNames = containers.Keys.ToList();
    for (int i = 0; i < containerNames.Count; i += 12)
    {
        List<string> group = containerNames.GetRange(i, Math.Min(12, containerNames.Count - i));
        string query = $"[[Contained in::{string.Join("||", group)}]]|?Contained in|?Contains item"
            + "|?Contains item.Has game id|?Has contained item chance|?Has contained item quantity|limit=500";
        string url = $"{ApiUrl}?action=ask&format=json&query={Uri.EscapeDataString(query)}";
        using JsonDocument doc = JsonDocument.Parse(await GetWithRetryAsync(url));
        if (doc.RootElement.TryGetProperty("query", out JsonElement qn)
            && qn.TryGetProperty("results", out JsonElement rn) && rn.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty row in rn.EnumerateObject())
            {
                JsonElement po = row.Value.GetProperty("printouts");
                if (FirstFulltext(po, "Contained in") is not { } container
                    || FirstFulltext(po, "Contains item") is not { } item)
                {
                    continue;
                }

                if (!contents.TryGetValue(container, out var rows))
                {
                    contents[container] = rows = [];
                }

                rows.Add((
                    item,
                    FirstInt(po, "Has game id"),
                    AllValues(po, "Has contained item chance").FirstOrDefault(),
                    FirstInt(po, "Has contained item quantity") ?? 1));
            }
        }

        Console.Error.WriteLine(
            $"  contents: {Math.Min(i + 12, containerNames.Count)}/{containerNames.Count} containers…");
        await Task.Delay(500);
    }

    List<ContainerContent> single = contents
        .Where(pair => containers.ContainsKey(pair.Key)
            && pair.Value is [{ ItemId: > 0, Quantity: > 0 } only]
            && string.Equals(only.Chance, "Guaranteed", StringComparison.OrdinalIgnoreCase))
        .Select(pair => new ContainerContent(
            containers[pair.Key], pair.Key, pair.Value[0].ItemId!.Value, pair.Value[0].Item, pair.Value[0].Quantity))
        .OrderBy(content => content.Container, StringComparer.Ordinal)
        .ToList();

    string outPath = Path.Combine(AppContext.BaseDirectory, "container-contents.json");
    await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(
        new
        {
            source = "https://wiki.guildwars2.com",
            note = "Vendor-sold containers holding exactly one item, guaranteed: opening one gives Quantity of ItemId.",
            count = single.Count,
            containers = single,
        },
        new JsonSerializerOptions { WriteIndented = true }));
    Console.Error.WriteLine($"Wrote {single.Count} single-item container(s) to {outPath}");
}

// Unlisted-items mode entry point. Achievement objectives (e.g. a legendary collection's pieces) often refer to items
// /v2/items doesn't list, so the app has no name for them. Collect every objective item id from /v2/achievements, keep
// the ones /v2/items doesn't return, and name them from the wiki's SMW [[Has game id::…]].
async Task ScrapeUnlistedItemsAsync()
{
    const string Gw2Api = "https://api.guildwars2.com/v2";
    using var api = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    api.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

    int[] achievementIds = JsonSerializer.Deserialize<int[]>(await api.GetStringAsync($"{Gw2Api}/achievements"))!;
    var objectiveItemIds = new SortedSet<int>();
    foreach (int[] chunk in achievementIds.Chunk(200))
    {
        using JsonDocument page = JsonDocument.Parse(
            await api.GetStringAsync($"{Gw2Api}/achievements?ids={string.Join(',', chunk)}"));
        foreach (JsonElement achievement in page.RootElement.EnumerateArray())
        {
            if (!achievement.TryGetProperty("bits", out JsonElement bits))
            {
                continue;
            }

            foreach (JsonElement bit in bits.EnumerateArray())
            {
                if (bit.TryGetProperty("type", out JsonElement type) && type.GetString() == "Item"
                    && bit.TryGetProperty("id", out JsonElement id))
                {
                    objectiveItemIds.Add(id.GetInt32());
                }
            }
        }
    }

    // Which the API lists: an ids query returns those it knows (an error object when it knows none).
    var listed = new HashSet<int>();
    foreach (int[] chunk in objectiveItemIds.Chunk(200))
    {
        using HttpResponseMessage response = await api.GetAsync($"{Gw2Api}/items?ids={string.Join(',', chunk)}");
        using JsonDocument page = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (page.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in page.RootElement.EnumerateArray())
            {
                listed.Add(item.GetProperty("id").GetInt32());
            }
        }
    }

    List<int> unlisted = objectiveItemIds.Where(id => !listed.Contains(id)).ToList();
    Console.Error.WriteLine(
        $"{achievementIds.Length} achievements, {objectiveItemIds.Count} objective item(s), "
        + $"{unlisted.Count} unlisted.");

    // The wiki page of each, by its game id; a page can carry several ids, so only the asked-for ones are kept. The
    // wiki caps a query's size, so a few ids per request, and a [[Has context::Item]] condition on top gets dropped:
    // the context is printed instead and pages of another context sharing the number (skills, effects) skipped.
    var names = new SortedDictionary<int, string>();
    foreach (int[] chunk in unlisted.Chunk(15))
    {
        var wanted = chunk.ToHashSet();
        string query =
            $"[[Has game id::{string.Join("||", chunk)}]]|?Has game id|?Has context|?Has canonical name|limit=500";
        string url = $"{ApiUrl}?action=ask&format=json&query={Uri.EscapeDataString(query)}";
        string body = await GetWithRetryAsync(url);
        if (body.Contains("\"error\"", StringComparison.Ordinal))
        {
            Console.Error.WriteLine(
                $"  The wiki refused the query for {chunk[0]}…: {body[..Math.Min(200, body.Length)]}");
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("query", out JsonElement q)
            && q.TryGetProperty("results", out JsonElement results)
            && results.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty page in results.EnumerateObject())
            {
                JsonElement printouts = page.Value.GetProperty("printouts");
                if (!AllValues(printouts, "Has context").Contains("Item")
                    || !printouts.TryGetProperty("Has game id", out JsonElement ids))
                {
                    continue;
                }

                foreach (JsonElement value in ids.EnumerateArray())
                {
                    if (value.ValueKind == JsonValueKind.Number && wanted.Contains(value.GetInt32()))
                    {
                        // The in-game name; the page title can carry a disambiguation, e.g. "Karka Hatchling
                        // (trophy 38)".
                        string name = AllValues(printouts, "Has canonical name").FirstOrDefault() ?? page.Name;
                        names.TryAdd(value.GetInt32(), name);
                    }
                }
            }
        }

        Console.Error.WriteLine($"  {names.Count}/{unlisted.Count} named…");
        await Task.Delay(600);
    }

    string path = Path.Combine(AppContext.BaseDirectory, "unlisted-items.json");
    string json = JsonSerializer.Serialize(
        new
        {
            source = "https://wiki.guildwars2.com",
            count = names.Count,
            items = names.Select(pair => new { Id = pair.Key, Name = pair.Value }),
        },
        new JsonSerializerOptions { WriteIndented = true });
    await File.WriteAllTextAsync(path, json);
    Console.Error.WriteLine(
        $"Wrote {names.Count} of {unlisted.Count} unlisted item name(s) to {path}; "
        + $"{unlisted.Count - names.Count} not on the wiki.");
}

// Vendor mode entry point: read the recipe artifact's ingredients and write their vendor offers.
// Pull the entire vendor catalog from SMW, keyed by GW2 item id (what Data.Static needs). We keep ALL items,
// not just untradeable ones — a vendor can undercut the trading post, so valuation needs min(vendor, TP) for
// everything. [[Has vendor::+]] in one sweep hits SMW's result-offset cap (~6000) and silently truncates, so
// instead we partition by cost-currency: each partition is small enough to page to completion. The chained
// ?Sells item.Has game id printout supplies each item's id.
async Task ScrapeVendorsAsync()
{
    // The sweep runs for a long time, and the wiki sheds load with 503s now and then. Progress is saved after every
    // partition (the currencies found, the partitions done, the offers so far), and every page is cached (see
    // GetOfferPageAsync), so a re-run picks up where the last one stopped instead of starting over. Both are removed
    // once the catalog is written.
    string progressPath = Path.Combine(AppContext.BaseDirectory, "vendor-progress.json");
    VendorProgress progress = File.Exists(progressPath)
        ? JsonSerializer.Deserialize<VendorProgress>(await File.ReadAllTextAsync(progressPath)) ?? new VendorProgress()
        : new VendorProgress();
    if (progress.Done.Count > 0)
    {
        Console.Error.WriteLine(
            $"Resuming: {progress.Done.Count} partition(s) and {progress.Items.Count} item(s) from {progressPath}.");
    }

    async Task SaveProgressAsync() =>
        await File.WriteAllTextAsync(progressPath, JsonSerializer.Serialize(progress));

    // Phase 1: discover the distinct cost-currencies. The SMW partition queries below match a currency's exact
    // text, so account currencies are seeded from the wiki's own Category:Currencies — those page titles are the
    // SMW-canonical names (e.g. "Tale of Dungeon Delving"). /v2/currencies names can differ ("Tales of Dungeon
    // Delving") and would silently match nothing, so they're only a belt-and-suspenders addition (and the source
    // of currency ids later). The SMW sweep then adds item-currencies (ecto, tokens, candy) — not account
    // currencies — that the catalog also prices in.
    Dictionary<string, int> costCurrencyIds = await FetchCurrencyIdsAsync();
    var currencies = new SortedSet<string>(progress.Currencies, StringComparer.Ordinal);
    if (currencies.Count == 0)
    {
        foreach (string c in await ListCategoryPagesAsync("Category:Currencies"))
        {
            currencies.Add(c);
        }
        foreach (string c in costCurrencyIds.Keys)
        {
            currencies.Add(c);
        }
        Console.Error.WriteLine($"Seeded {currencies.Count} account currenc(ies) from Category:Currencies + /v2; sweeping SMW for item-currencies…");
        await ForEachOfferAsync("[[Has vendor::+]]|?Has item cost", po =>
        {
            foreach (CostComponent c in ReadCost(po))
            {
                currencies.Add(c.Currency);
            }
        });
        progress.Currencies = currencies.ToList();
        await SaveProgressAsync();
    }
    Console.Error.WriteLine($"Found {currencies.Count} cost-currenc(ies). Fetching each partition…");

    // Phase 2: fetch each currency's offers to completion. A multi-currency offer (e.g. coin + a token) shows
    // up in every one of its currencies' partitions, so de-dup offers by a content key. A currency that still
    // exceeds the cap (Coin) is sub-split by the sold item's rarity until every leaf fits.
    var byItem = new Dictionary<string, VendorItem>(progress.Items, StringComparer.OrdinalIgnoreCase);
    var seenOffers = new HashSet<string>(progress.SeenOffers);
    async Task FinishPartitionAsync(string partition)
    {
        progress.Done.Add(partition);
        progress.Items = byItem;
        progress.SeenOffers = seenOffers;
        await SaveProgressAsync();
    }

    try
    {
        foreach (string currency in currencies)
        {
            // SMW query values can't contain the markup delimiters, and an empty one matches nothing.
            if (currency.Length == 0 || currency.IndexOfAny(['|', '[', ']', '{', '}', '=', '#', '<', '>']) >= 0
                || progress.Done.Contains(currency))
            {
                continue;
            }

            await FetchPartitionAsync(
                currency,
                $"[[Has vendor::+]][[Has item cost.Has item currency::{currency}]]",
                byItem,
                seenOffers,
                dimIndex: 0);
            await FinishPartitionAsync(currency);
        }
    }
    catch (HttpRequestException ex)
    {
        Console.Error.WriteLine(
            $"  [warn] wiki throttled us ({ex.Message}); stopping early with {byItem.Count} item(s). Re-run 'vendors' to continue.");
    }

    // Phase 3: every offer, whatever it costs, split by the sold item's rarity and type. The currency partitions
    // only reach the currencies Phase 1's capped sweep happened to see, so an item paid for with an item-currency
    // outside it (e.g. Gift of Bloodstone Magic, for Blood Ruby, Jade Shard and Orrian Pearl) was never fetched.
    // Offers already collected are de-duplicated.
    const string AllOffers = "(all offers)";
    try
    {
        if (!progress.Done.Contains(AllOffers))
        {
            await FetchPartitionAsync("all offers", "[[Has vendor::+]]", byItem, seenOffers, dimIndex: 0);
            await FinishPartitionAsync(AllOffers);
        }
    }
    catch (HttpRequestException ex)
    {
        Console.Error.WriteLine(
            $"  [warn] wiki throttled us ({ex.Message}); stopping early with {byItem.Count} item(s). Re-run 'vendors' to continue.");
    }

    // An unfinished sweep would write a catalog missing whole partitions; stop and let a re-run resume instead.
    int unfinished = currencies.Count(c => c.Length > 0
        && c.IndexOfAny(['|', '[', ']', '{', '}', '=', '#', '<', '>']) < 0
        && !progress.Done.Contains(c)) + (progress.Done.Contains(AllOffers) ? 0 : 1);
    if (unfinished > 0)
    {
        Console.Error.WriteLine(
            $"{unfinished} partition(s) unfinished; progress saved to {progressPath}. Re-run 'vendors' to continue.");
        Environment.ExitCode = 1;
        return;
    }

    // Resolve each cost currency to an id so a price is joinable: an item-currency (ecto, tokens, candy) → its
    // /v2/items id via the wiki's Has game id; an account currency (Coin, Karma, Volatile Magic, …) → its
    // /v2/currencies id from the official API. A name may be both; we set whichever applies (or both).
    List<string> currencyNames = byItem.Values
        .SelectMany(v => v.Offers)
        .SelectMany(o => o.Cost)
        .Select(c => c.Currency)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
    Console.Error.WriteLine($"Resolving ids for {currencyNames.Count} distinct cost-currenc(ies)…");
    Dictionary<string, int> costItemIds = await ResolveIdsAsync(currencyNames);
    // costCurrencyIds was already fetched in Phase 1 (used to seed the currency partitions).

    List<VendorItem> vendorItems = byItem.Values
        .Select(v => v with
        {
            Offers = v.Offers
                .Select(o => o with
                {
                    Cost = o.Cost
                        .Select(c => c with
                        {
                            ItemId = costItemIds.TryGetValue(c.Currency, out int iid) ? iid : null,
                            CurrencyId = costCurrencyIds.TryGetValue(c.Currency, out int cid) ? cid : null,
                        })
                        .ToList(),
                })
                .ToList(),
        })
        .Select(WithStatVersionIds)
        .OrderBy(v => v.Item, StringComparer.OrdinalIgnoreCase)
        .ToList();

    string vendorPath = Path.Combine(AppContext.BaseDirectory, "vendor-items.json");
    string vendorJson = JsonSerializer.Serialize(
        new
        {
            source = "https://wiki.guildwars2.com",
            note = "Every item sold by a vendor, keyed by GW2 item id. Cost may be coin or a currency/item (with its id), possibly multi-component.",
            count = vendorItems.Count,
            items = vendorItems,
        },
        new JsonSerializerOptions { WriteIndented = true });
    await File.WriteAllTextAsync(vendorPath, vendorJson);
    File.Delete(progressPath);
    Directory.Delete(OfferPageCache, recursive: true);
    Console.Error.WriteLine($"Wrote {vendorItems.Count} vendor-sold item(s) to {vendorPath}");
}

// Fetch one partition to completion. If it hits SMW's offset cap, sub-split by the next dimension — the sold
// item's rarity, then its type — and recurse. Split values are *discovered* from the capped fetch itself (no
// hardcoded vocabulary to drift), and the partial parent fetch + per-leaf overlap is handled by de-dup.
async Task FetchPartitionAsync(
    string label, string baseCondition, Dictionary<string, VendorItem> byItem, HashSet<string> seen, int dimIndex)
{
    const string OfferPrintouts =
        "|?Sells item|?Sells item.Has game id|?Has vendor|?Has item cost|?Has item quantity"
        + "|?Sells item.Has item rarity|?Sells item.Has item type|?Is historical|?Has requirement";
    // Each split dimension: the condition property (chained onto the sold item, or direct on the offer) and
    // the JSON printout key it returns under. Ordered coarse → fine; the last (vendor) breaks up anything that
    // a single rarity+type leaf still can't fit (e.g. the huge karma recipe-sheet catalog).
    (string Condition, string Key)[] dims =
    [
        ("Sells item.Has item rarity", "Has item rarity"),
        ("Sells item.Has item type", "Has item type"),
    ];

    var nextValues = new SortedSet<string>(StringComparer.Ordinal);
    (int count, bool capped) = await ForEachOfferAsync(baseCondition + OfferPrintouts, po =>
    {
        AddOffer(po, byItem, seen);
        if (dimIndex < dims.Length)
        {
            foreach (string v in AllValues(po, dims[dimIndex].Key))
            {
                nextValues.Add(v);
            }
        }
    });

    if (capped && dimIndex < dims.Length)
    {
        Console.Error.WriteLine(
            $"  [{label}] {count} offer(s) — hit cap, splitting by {dims[dimIndex].Key} ({nextValues.Count} values)…");
        foreach (string value in nextValues)
        {
            if (value.IndexOfAny(['|', '[', ']', '{', '}', '=', '#', '<', '>']) >= 0)
            {
                continue;
            }

            await FetchPartitionAsync(
                $"{label}/{value}",
                $"{baseCondition}[[{dims[dimIndex].Condition}::{value}]]",
                byItem,
                seen,
                dimIndex + 1);
        }
    }
    else if (capped)
    {
        // Out of split dimensions but still over the cap (e.g. the huge karma recipe-sheet leaf). Finish it
        // with keyset (cursor) pagination by game id — one walk instead of fanning out by vendor.
        Console.Error.WriteLine($"  [{label}] {count} offer(s) — capped after all splits; finishing via keyset pagination…");
        int got = await FetchByKeysetAsync(baseCondition, po => AddOffer(po, byItem, seen));
        Console.Error.WriteLine($"  [{label}] keyset added {got} more offer(s); {byItem.Count} item(s) total");
    }
    else
    {
        Console.Error.WriteLine($"  [{label}] {count} offer(s); {byItem.Count} item(s) total");
    }
}

// Walk a leaf that still exceeds the offset cap using keyset pagination: sort by the sold item's game id and
// each page ask for ids greater than the last seen, so we never use a growing (capped) offset. Safe within a
// narrow leaf (a single rarity+type), where items are effectively single-id and none has >500 vendor offers.
async Task<int> FetchByKeysetAsync(string baseCondition, Action<JsonElement> handle)
{
    const string OfferPrintouts =
        "|?Sells item|?Sells item.Has game id|?Has vendor|?Has item cost|?Has item quantity"
        + "|?Sells item.Has item rarity|?Sells item.Has item type|?Is historical|?Has requirement";
    int cursor = -1;
    int total = 0;
    while (true)
    {
        string query = $"{baseCondition}[[Sells item.Has game id::>{cursor}]]{OfferPrintouts}"
            + "|sort=Sells item.Has game id|order=asc|limit=500";
        string url = $"{ApiUrl}?action=ask&format=json&query={Uri.EscapeDataString(query)}";

        using JsonDocument doc = JsonDocument.Parse(await GetOfferPageAsync(url));
        if (!doc.RootElement.TryGetProperty("query", out JsonElement qn) || !qn.TryGetProperty("results", out JsonElement rn))
        {
            break;
        }

        IEnumerable<JsonElement> offers = rn.ValueKind == JsonValueKind.Object
            ? rn.EnumerateObject().Select(p => p.Value)
            : rn.EnumerateArray();
        int page = 0;
        int maxId = cursor;
        foreach (JsonElement offer in offers)
        {
            if (offer.TryGetProperty("printouts", out JsonElement po))
            {
                handle(po);
                if (FirstInt(po, "Has game id") is int id && id > maxId)
                {
                    maxId = id;
                }
            }

            page++;
            total++;
        }

        if (page == 0 || maxId <= cursor)
        {
            break; // no rows, or the cursor can't advance (all share one id) — stop rather than loop
        }

        cursor = maxId;
        await Task.Delay(500);
    }

    return total;
}

// Account currencies (Karma, Coin, Volatile Magic, …) have /v2/currencies ids, not item ids. One API call
// gives the full name → currency-id map.
async Task<Dictionary<string, int>> FetchCurrencyIdsAsync()
{
    var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    try
    {
        string body = await http.GetStringAsync("https://api.guildwars2.com/v2/currencies?ids=all");
        using JsonDocument doc = JsonDocument.Parse(body);
        foreach (JsonElement c in doc.RootElement.EnumerateArray())
        {
            if (c.TryGetProperty("name", out JsonElement n) && n.GetString() is { } name
                && c.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.Number)
            {
                map[name] = id.GetInt32();
            }
        }

        Console.Error.WriteLine($"  fetched {map.Count} currency id(s) from /v2/currencies.");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"  [warn] /v2/currencies fetch failed: {ex.Message}");
    }

    return map;
}

// Resolve item/currency page names → GW2 game id via SMW's Has game id, OR-batched under the depth cap.
// Pages with a multi-valued game id resolve to the first. Throttling is caught: returns what it has.
async Task<Dictionary<string, int>> ResolveIdsAsync(IEnumerable<string> rawNames)
{
    var idByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    List<string> names = rawNames
        .Where(n => !string.IsNullOrWhiteSpace(n) && n.IndexOfAny(['|', '[', ']', '{', '}', '=', '#', '<', '>']) < 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
    const int Batch = 12; // SMW OR-query depth cap

    try
    {
        for (int i = 0; i < names.Count; i += Batch)
        {
            List<string> group = names.GetRange(i, Math.Min(Batch, names.Count - i));
            string query = "[[" + string.Join("||", group) + "]]|?Has game id|limit=500";
            string url = $"{ApiUrl}?action=ask&format=json&query={Uri.EscapeDataString(query)}";

            using JsonDocument doc = JsonDocument.Parse(await GetWithRetryAsync(url));
            if (doc.RootElement.TryGetProperty("query", out JsonElement qn)
                && qn.TryGetProperty("results", out JsonElement rn)
                && rn.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty res in rn.EnumerateObject())
                {
                    string? title = res.Value.TryGetProperty("fulltext", out JsonElement ft) ? ft.GetString() : null;
                    int? id = res.Value.TryGetProperty("printouts", out JsonElement po) ? FirstInt(po, "Has game id") : null;
                    if (title is not null && id is not null)
                    {
                        idByName[title] = id.Value;
                    }
                }
            }

            if (i % (Batch * 20) == 0)
            {
                Console.Error.WriteLine($"  ids: {Math.Min(i + Batch, names.Count)}/{names.Count} names queried, {idByName.Count} resolved…");
            }

            await Task.Delay(500);
        }
    }
    catch (HttpRequestException ex)
    {
        Console.Error.WriteLine($"  [warn] id resolution throttled ({ex.Message}); {idByName.Count} resolved. Re-run to fill the rest.");
    }

    return idByName;
}

// Ids for names that share a wiki page with other items of the same name, as a recipe writes them: "Triumphant Hero's
// Raiment (legendary)" (the page's item of that rarity) or "Triumphant Hero's Raiment#item2" (the page's second item,
// here the ascended coat). The plain name points at the page, which holds several ids, so ResolveIdsAsync can't tell
// which is meant. Each item on such a page is its own subobject, with its game id and rarity.
async Task<Dictionary<string, int>> ResolveVariantIdsAsync(IEnumerable<string> rawNames)
{
    var idByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    var rarity = new Regex(@"^(?<name>.+) \((?<rarity>Basic|Fine|Masterwork|Rare|Exotic|Ascended|Legendary)\)$",
        RegexOptions.IgnoreCase);
    List<string> names = rawNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // "X#itemN": the subobject itself, a few to a query.
    List<string> sections = names
        .Where(n => Regex.IsMatch(n, @"#item\d+$") && n.IndexOfAny(['|', '[', ']', '{', '}', '=', '<', '>']) < 0)
        .ToList();
    foreach (string[] group in sections.Chunk(12))
    {
        string query = "[[" + string.Join("||", group) + "]]|?Has game id|limit=500";
        using JsonDocument doc = JsonDocument.Parse(
            await GetWithRetryAsync($"{ApiUrl}?action=ask&format=json&query={Uri.EscapeDataString(query)}"));
        if (doc.RootElement.TryGetProperty("query", out JsonElement qn)
            && qn.TryGetProperty("results", out JsonElement rn) && rn.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty result in rn.EnumerateObject())
            {
                if (FirstInt(result.Value.GetProperty("printouts"), "Has game id") is int id)
                {
                    idByName[result.Name] = id;
                }
            }
        }

        await Task.Delay(500);
    }

    // "X (rarity)": the item named X of that rarity, when there's exactly one.
    foreach (string name in names)
    {
        Match match = rarity.Match(name);
        if (!match.Success || match.Groups["name"].Value.IndexOfAny(['|', '[', ']', '{', '}', '=', '#', '<', '>']) >= 0)
        {
            continue;
        }

        // Recipes write the rarity in lower case ("(legendary)"); the property holds it capitalised.
        string rarityName = char.ToUpperInvariant(match.Groups["rarity"].Value[0])
            + match.Groups["rarity"].Value[1..].ToLowerInvariant();
        string query = $"[[Has canonical name::{match.Groups["name"].Value}]]"
            + $"[[Has item rarity::{rarityName}]]|?Has game id|limit=50";
        using JsonDocument doc = JsonDocument.Parse(
            await GetWithRetryAsync($"{ApiUrl}?action=ask&format=json&query={Uri.EscapeDataString(query)}"));
        if (doc.RootElement.TryGetProperty("query", out JsonElement qn)
            && qn.TryGetProperty("results", out JsonElement rn) && rn.ValueKind == JsonValueKind.Object)
        {
            List<int> ids = rn.EnumerateObject()
                .Select(result => FirstInt(result.Value.GetProperty("printouts"), "Has game id"))
                .OfType<int>()
                .Distinct()
                .ToList();
            if (ids is [int only])
            {
                idByName[name] = only;
            }
        }

        await Task.Delay(500);
    }

    Console.Error.WriteLine($"  shared-page names: {idByName.Count} of "
        + $"{sections.Count + names.Count(n => rarity.IsMatch(n))} resolved.");
    return idByName;
}

// A vendor item, its id and its offers' cost ids filled in for a name with several stat versions (statVersionIds).
VendorItem WithStatVersionIds(VendorItem item) => item with
{
    GameId = item.GameId ?? (statVersionIds.TryGetValue(item.Item, out int id) ? id : null),
    Offers = item.Offers
        .Select(offer => offer with
        {
            Cost = offer.Cost
                .Select(c => c.ItemId is null && c.CurrencyId is null
                    && statVersionIds.TryGetValue(c.Currency, out int costId) ? c with { ItemId = costId } : c)
                .ToList(),
        })
        .ToList(),
};

// Vendor-ids mode entry point: reads a vendor catalog (the scrape's vendor-items.json, or the embedded .json.gz),
// applies WithStatVersionIds to it, and writes vendor-items.json.
async Task FillVendorIdsAsync(string path)
{
    await using Stream file = File.OpenRead(path);
    await using Stream json = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
        ? new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress)
        : file;
    using JsonDocument doc = await JsonDocument.ParseAsync(json);
    List<VendorItem> items = doc.RootElement.GetProperty("items").Deserialize<List<VendorItem>>()!
        .Select(WithStatVersionIds)
        .ToList();

    string outPath = Path.Combine(AppContext.BaseDirectory, "vendor-items.json");
    await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(
        new
        {
            source = doc.RootElement.GetProperty("source").GetString(),
            note = doc.RootElement.GetProperty("note").GetString(),
            count = items.Count,
            items,
        },
        new JsonSerializerOptions { WriteIndented = true }));
    Console.Error.WriteLine($"Wrote {items.Count} vendor-sold item(s) to {outPath}");
}

// Forge-ids mode entry point: reads a recipe file (the scrape's mystic-forge-recipes.json, or the embedded .json.gz),
// fills in the ids ResolveVariantIdsAsync can find for names still without one, and writes mystic-forge-recipes.json.
async Task FillForgeIdsAsync(string path)
{
    await using Stream file = File.OpenRead(path);
    await using Stream json = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
        ? new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress)
        : file;
    using JsonDocument doc = await JsonDocument.ParseAsync(json);
    List<Recipe> recipes = doc.RootElement.GetProperty("recipes").Deserialize<List<Recipe>>()!;

    List<string> missing = recipes
        .SelectMany(r => r.Ingredients.Where(ing => ing.Id is null).Select(ing => ing.Name)
            .Concat(r.OutputId is null ? [r.Output] : []))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
    Console.Error.WriteLine($"{recipes.Count} recipe(s), {missing.Count} name(s) without an id.");
    Dictionary<string, int> ids = await ResolveVariantIdsAsync(missing);

    List<Recipe> filled = recipes
        .Select(r => r with
        {
            OutputId = r.OutputId ?? (ids.TryGetValue(r.Output, out int oid) ? oid : null),
            Ingredients = r.Ingredients
                .Select(ing => ing.Id is null && ids.TryGetValue(ing.Name, out int iid) ? ing with { Id = iid } : ing)
                .ToList(),
        })
        .ToList();

    string outPath = Path.Combine(AppContext.BaseDirectory, "mystic-forge-recipes.json");
    await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(
        new
        {
            source = doc.RootElement.GetProperty("source").GetString(),
            category = doc.RootElement.GetProperty("category").GetString(),
            count = filled.Count,
            recipes = filled,
        },
        new JsonSerializerOptions { WriteIndented = true }));
    Console.Error.WriteLine($"Wrote {filled.Count} recipe(s) to {outPath}");
}

// Distinct values of a printout, handling both plain-text properties (rarity, type) and page properties
// (vendor → an object carrying `fulltext`).
static IEnumerable<string> AllValues(JsonElement printouts, string property)
{
    if (printouts.TryGetProperty(property, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
    {
        foreach (JsonElement e in arr.EnumerateArray())
        {
            if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s)
            {
                yield return s;
            }
            else if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("fulltext", out JsonElement ft)
                     && ft.GetString() is { Length: > 0 } page)
            {
                yield return page;
            }
        }
    }
}

// Page through an `ask` query's vendor-offer subobjects, invoking `handle` with each offer's printouts.
// Returns the offer count and whether it likely hit SMW's offset cap (continue-offset stopped advancing
// while a full page was still being returned — i.e. more rows exist than the wiki will hand out).
async Task<(int Count, bool Capped)> ForEachOfferAsync(string queryBody, Action<JsonElement> handle)
{
    int offset = 0;
    int count = 0;
    bool capped = false;
    while (true)
    {
        string url = $"{ApiUrl}?action=ask&format=json&query={Uri.EscapeDataString($"{queryBody}|limit=500|offset={offset}")}";
        using JsonDocument doc = JsonDocument.Parse(await GetOfferPageAsync(url));
        if (!doc.RootElement.TryGetProperty("query", out JsonElement queryNode)
            || !queryNode.TryGetProperty("results", out JsonElement resultsNode))
        {
            string detail = doc.RootElement.TryGetProperty("error", out JsonElement err) ? err.ToString() : "(no query node)";
            Console.Error.WriteLine($"  [warn] query returned no results node; stopping partition. {detail}");
            break;
        }

        // Results are an object (keyed by subobject id) when matched, an empty array [] when not.
        IEnumerable<JsonElement> offers = resultsNode.ValueKind == JsonValueKind.Object
            ? resultsNode.EnumerateObject().Select(p => p.Value)
            : resultsNode.EnumerateArray();
        int page = 0;
        foreach (JsonElement offer in offers)
        {
            if (offer.TryGetProperty("printouts", out JsonElement po))
            {
                handle(po);
            }

            page++;
            count++;
        }

        if (doc.RootElement.TryGetProperty("query-continue-offset", out JsonElement off)
            && off.ValueKind == JsonValueKind.Number)
        {
            if (off.GetInt32() > offset)
            {
                offset = off.GetInt32();
            }
            else
            {
                capped = page >= 500; // continue requested but offset won't advance → the wiki's cap
                break;
            }
        }
        else
        {
            break; // no continuation → clean end
        }

        await Task.Delay(500);
    }

    return (count, capped);
}

static List<CostComponent> ReadCost(JsonElement printouts)
{
    var cost = new List<CostComponent>();
    if (printouts.TryGetProperty("Has item cost", out JsonElement costs) && costs.ValueKind == JsonValueKind.Array)
    {
        foreach (JsonElement c in costs.EnumerateArray())
        {
            if (RecordItem(c, "Has item currency") is { } currency
                && int.TryParse(RecordItem(c, "Has item value"), out int value))
            {
                cost.Add(new CostComponent(value, currency, null, null)); // ItemId/CurrencyId filled in a later pass
            }
        }
    }

    return cost;
}

static void AddOffer(JsonElement po, Dictionary<string, VendorItem> byItem, HashSet<string> seenOffers)
{
    if (FirstFulltext(po, "Sells item") is not { } item)
    {
        return;
    }

    string vendor = FirstFulltext(po, "Has vendor") ?? "";

    // Skip retired offers. The wiki keeps superseded vendor data on ".../historical" subpages — e.g. the old
    // per-dungeon-token price (Ascalonian Tear) before dungeon tokens were unified into Tale of Dungeon Delving.
    // Ingesting them tags an item with a stale, no-longer-spendable currency alongside its current one.
    if (vendor.Contains("/historical", StringComparison.OrdinalIgnoreCase))
    {
        return;
    }

    // And offers the wiki marks historical on the vendor's own page (e.g. the Battle Master's old Gift of Battle for
    // Badges of Honor, now only earned).
    if (po.TryGetProperty("Is historical", out JsonElement historical) && historical.ValueKind == JsonValueKind.Array
        && historical.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() is "t" or "true"))
    {
        return;
    }

    List<CostComponent> cost = ReadCost(po);
    int quantity = FirstInt(po, "Has item quantity") ?? 1;

    // A multi-currency offer appears once per cost-currency partition; collapse those repeats.
    string key = $"{item}{vendor}{quantity}{string.Join('+', cost.Select(c => $"{c.Value} {c.Currency}"))}";
    if (!seenOffers.Add(key))
    {
        return;
    }

    if (!byItem.TryGetValue(item, out VendorItem? vi))
    {
        // The chained ?Sells item.Has game id printout lands under the key "Has game id".
        vi = new VendorItem(FirstInt(po, "Has game id"), item, []);
        byItem[item] = vi;
    }

    // What it takes to be offered it at all, e.g. "the festival [[Lunar New Year]]".
    string? requirement = po.TryGetProperty("Has requirement", out JsonElement req)
        && req.ValueKind == JsonValueKind.Array && req.GetArrayLength() > 0 && req[0].ValueKind == JsonValueKind.String
            ? req[0].GetString()
            : null;
    vi.Offers.Add(new VendorOffer(vendor, quantity, cost, requirement));
}

static string? FirstFulltext(JsonElement printouts, string property)
{
    if (printouts.TryGetProperty(property, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array
        && arr.GetArrayLength() > 0 && arr[0].TryGetProperty("fulltext", out JsonElement ft))
    {
        return ft.GetString();
    }

    return null;
}

static int? FirstInt(JsonElement printouts, string property)
{
    if (printouts.TryGetProperty(property, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array
        && arr.GetArrayLength() > 0)
    {
        JsonElement e = arr[0];
        if (e.ValueKind == JsonValueKind.Number)
        {
            return e.GetInt32();
        }

        if (e.ValueKind == JsonValueKind.String && int.TryParse(e.GetString(), out int n))
        {
            return n;
        }
    }

    return null;
}

// A record-typed SMW value: { "<sub>": { "item": ["<value>"] } }.
static string? RecordItem(JsonElement record, string subProperty)
{
    if (record.TryGetProperty(subProperty, out JsonElement s) && s.TryGetProperty("item", out JsonElement items)
        && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() > 0)
    {
        return items[0].GetString();
    }

    return null;
}

// The wiki sits behind a CDN that 403/429s bursty automated traffic, so every request retries with
// exponential backoff. A request can't be re-sent, so callers pass a factory we re-invoke per attempt.
async Task<string> SendWithRetryAsync(Func<HttpRequestMessage> makeRequest)
{
    for (int attempt = 1; ; attempt++)
    {
        try
        {
            using HttpRequestMessage req = makeRequest();
            using HttpResponseMessage resp = await http.SendAsync(req);
            int code = (int)resp.StatusCode;
            // Up to about six minutes in all: the wiki's 503s ("Backend fetch failed") can last minutes.
            if ((code == 403 || code == 429 || code >= 500) && attempt < 9)
            {
                int waitMs = 1000 * Math.Min((int)Math.Pow(2, attempt), 120); // 2s, 4s, … 64s, then 120s
                Console.Error.WriteLine($"  HTTP {code}; backing off {waitMs}ms (attempt {attempt})…");
                await Task.Delay(waitMs);
                continue;
            }

            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync();
        }
        catch (HttpRequestException) when (attempt < 9)
        {
            await Task.Delay(1000 * Math.Min((int)Math.Pow(2, attempt), 120));
        }
    }
}

// A page of vendor offers, from the page cache when an earlier run already fetched it. A big partition takes many
// pages, and a 503 partway used to throw all of them away; with the cache a re-run replays them without asking the
// wiki and continues from the first page it never got.
async Task<string> GetOfferPageAsync(string url)
{
    string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(url)));
    string path = Path.Combine(OfferPageCache, key + ".json");
    if (File.Exists(path))
    {
        return await File.ReadAllTextAsync(path);
    }

    string body = await GetWithRetryAsync(url);
    Directory.CreateDirectory(OfferPageCache);
    await File.WriteAllTextAsync(path, body);
    return body;
}

// maxlag asks the wiki to shed our load first if its database replicas fall behind. The CDN sometimes answers
// with a 200 HTML page instead of the JSON asked for, so that's retried too; if it persists, it surfaces as an
// HttpRequestException so a scrape stops early with what it has rather than crashing.
async Task<string> GetWithRetryAsync(string url)
{
    for (int attempt = 1; ; attempt++)
    {
        string body = await SendWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, url + "&maxlag=5"));
        if (!body.TrimStart().StartsWith('<'))
        {
            return body;
        }

        if (attempt >= 6)
        {
            throw new HttpRequestException("The wiki kept answering with HTML instead of JSON.");
        }

        int waitMs = 1000 * (int)Math.Pow(2, attempt);
        Console.Error.WriteLine($"  HTML instead of JSON; backing off {waitMs}ms (attempt {attempt})…");
        await Task.Delay(waitMs);
    }
}

async Task<List<string>> ListCategoryPagesAsync(string category)
{
    var result = new List<string>();
    string? cont = null;
    do
    {
        string url = $"{ApiUrl}?action=query&list=categorymembers&format=json&formatversion=2"
            + $"&cmtitle={Uri.EscapeDataString(category)}&cmtype=page&cmlimit=500"
            + (cont is null ? "" : $"&cmcontinue={Uri.EscapeDataString(cont)}");

        using JsonDocument doc = JsonDocument.Parse(await GetWithRetryAsync(url));
        foreach (JsonElement m in doc.RootElement.GetProperty("query").GetProperty("categorymembers").EnumerateArray())
        {
            if (m.TryGetProperty("title", out JsonElement t) && t.GetString() is { } title)
            {
                result.Add(title);
            }
        }

        cont = doc.RootElement.TryGetProperty("continue", out JsonElement c)
               && c.TryGetProperty("cmcontinue", out JsonElement cc)
            ? cc.GetString()
            : null;
        if (cont is not null)
        {
            await Task.Delay(600);
        }
    } while (cont is not null);

    return result;
}

async Task<List<(string Title, string Wikitext)>> FetchWikitextAsync(List<string> batch)
{
    // Special:Export returns the current wikitext of all requested pages as one MediaWiki XML document.
    string xml = await SendWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Post, ExportUrl)
    {
        Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["pages"] = string.Join("\n", batch),
            ["curonly"] = "1",
            ["action"] = "submit",
        }),
    });

    var result = new List<(string, string)>();
    XDocument doc = XDocument.Parse(xml);
    foreach (XElement page in doc.Descendants().Where(e => e.Name.LocalName == "page"))
    {
        string? title = page.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value;
        string? text = page.Descendants().FirstOrDefault(e => e.Name.LocalName == "text")?.Value;
        if (title is not null && text is not null)
        {
            result.Add((title, text));
        }
    }

    return result;
}

// A page may hold several {{recipe}} blocks (different sources/disciplines); keep only Mystic Forge ones.
static IEnumerable<Recipe> ParseMysticForgeRecipes(string title, string wikitext)
{
    foreach (string block in ExtractTemplates(wikitext, "recipe"))
    {
        Dictionary<string, string> f = ParseTemplateFields(block);
        if (!f.TryGetValue("source", out string? source) || !IsMysticForge(CleanWiki(source).Trim()))
        {
            continue;
        }

        string nameField = f.GetValueOrDefault("name") ?? "";
        string output = FirstNonEmpty(f.GetValueOrDefault("link"), f.GetValueOrDefault("result"), StripLeadingQty(nameField));
        if (string.IsNullOrWhiteSpace(output))
        {
            // On a dedicated item page the recipe omits its output name (it defaults to the page itself);
            // fall back to the page title, dropping any "/Recipes"-style subpage suffix.
            output = title.Split('/')[0];
        }

        var ingredients = new List<Ingredient>();
        for (int n = 1; f.TryGetValue($"ingredient{n}", out string? ing); n++)
        {
            if (string.IsNullOrWhiteSpace(ing))
            {
                continue;
            }

            (int count, string ingName) = SplitQtyName(ing);
            if (!string.IsNullOrWhiteSpace(ingName))
            {
                ingredients.Add(new Ingredient(count, ingName, null));
            }
        }

        if (ingredients.Count == 0)
        {
            continue;
        }

        // The wiki sometimes spreads one ingredient across several slots (e.g. "3 Crest" ×3); fold same-named
        // entries into a single summed quantity so consumers can cost the recipe directly.
        List<Ingredient> merged = ingredients
            .GroupBy(ing => ing.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new Ingredient(g.Sum(x => x.Count), g.First().Name, null))
            .ToList();

        // Output yield lives in the template's `quantity` field (e.g. promotions: quantity=40, upper quantity=200);
        // fall back to a leading qty on the name, then 1. The upper bound defaults to the lower (fixed yield).
        int lower = LeadingInt(f.GetValueOrDefault("quantity") ?? "") ?? LeadingInt(nameField) ?? 1;
        int upper = LeadingInt(f.GetValueOrDefault("upper quantity") ?? "") ?? lower;
        yield return new Recipe(CleanWiki(output).Trim(), null, lower, upper, merged, title);
    }
}

// Returns the inner-to-outer text of each {{<name> ...}} invocation, brace-matched (templates nest).
static IEnumerable<string> ExtractTemplates(string text, string name)
{
    var opener = new Regex(@"\{\{\s*" + Regex.Escape(name) + @"\s*(?=[|}])", RegexOptions.IgnoreCase);
    int from = 0;
    while (true)
    {
        Match m = opener.Match(text, from);
        if (!m.Success)
        {
            yield break;
        }

        int start = m.Index;
        int depth = 0;
        int j = start;
        for (; j < text.Length - 1; j++)
        {
            if (text[j] == '{' && text[j + 1] == '{')
            {
                depth++;
                j++;
            }
            else if (text[j] == '}' && text[j + 1] == '}')
            {
                depth--;
                j++;
                if (depth == 0)
                {
                    j++;
                    break;
                }
            }
        }

        yield return text.Substring(start, Math.Min(j, text.Length) - start);
        from = j;
    }
}

static Dictionary<string, string> ParseTemplateFields(string block)
{
    string inner = block.Trim();
    if (inner.StartsWith("{{"))
    {
        inner = inner[2..];
    }

    if (inner.EndsWith("}}"))
    {
        inner = inner[..^2];
    }

    var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    List<string> parts = SplitTopLevel(inner, '|');
    foreach (string part in parts.Skip(1)) // parts[0] is the template name
    {
        int eq = part.IndexOf('=');
        if (eq < 0)
        {
            continue;
        }

        fields[part[..eq].Trim()] = part[(eq + 1)..].Trim();
    }

    return fields;
}

// Split on `sep` only at the top level — ignoring separators nested in {{...}} or [[...]].
static List<string> SplitTopLevel(string s, char sep)
{
    var result = new List<string>();
    int curly = 0;
    int square = 0;
    int last = 0;
    for (int k = 0; k < s.Length; k++)
    {
        if (k < s.Length - 1 && s[k] == '{' && s[k + 1] == '{')
        {
            curly++;
            k++;
        }
        else if (k < s.Length - 1 && s[k] == '}' && s[k + 1] == '}')
        {
            curly = Math.Max(0, curly - 1);
            k++;
        }
        else if (k < s.Length - 1 && s[k] == '[' && s[k + 1] == '[')
        {
            square++;
            k++;
        }
        else if (k < s.Length - 1 && s[k] == ']' && s[k + 1] == ']')
        {
            square = Math.Max(0, square - 1);
            k++;
        }
        else if (s[k] == sep && curly == 0 && square == 0)
        {
            result.Add(s[last..k]);
            last = k + 1;
        }
    }

    result.Add(s[last..]);
    return result;
}

// "6 Philosopher's Stone" -> (6, "Philosopher's Stone"); "Mystic Coin" -> (1, "Mystic Coin").
static (int Count, string Name) SplitQtyName(string raw)
{
    string s = CleanWiki(raw).Trim();
    Match m = Regex.Match(s, @"^(\d+)\s+(.+)$");
    return m.Success ? (int.Parse(m.Groups[1].Value), m.Groups[2].Value.Trim()) : (1, s);
}

static int? LeadingInt(string s)
{
    Match m = Regex.Match(CleanWiki(s).Trim(), @"^(\d+)");
    return m.Success ? int.Parse(m.Groups[1].Value) : null;
}

static string StripLeadingQty(string s) => Regex.Replace(CleanWiki(s).Trim(), @"^\d+\s+", "");

// [[target|display]] -> display, [[target]] -> target; leaves plain text untouched.
static string CleanWiki(string s)
{
    s = Regex.Replace(s, @"\[\[([^\]|]+)\|([^\]]+)\]\]", "$2");
    s = Regex.Replace(s, @"\[\[([^\]]+)\]\]", "$1");
    return s;
}

static string FirstNonEmpty(params string?[] values) =>
    values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

// The {{recipe}} template writes the Mystic Forge source as either "Mystic Forge" or the shorthand
// "mystic" (used on infused ascended trinkets, which are forged). Both mean the Mystic Forge.
static bool IsMysticForge(string source) =>
    source.Equals("Mystic Forge", StringComparison.OrdinalIgnoreCase)
    || source.Equals("mystic", StringComparison.OrdinalIgnoreCase);

// OutputCountLower/Upper bound the yield: equal (usually 1) for an ordinary fixed-yield recipe, a range for the
// random-yield Mystic Forge material promotions (e.g. Mithril Ore "40 – 200"). Consumers average them.
internal sealed record Recipe(
    string Output, int? OutputId, int OutputCountLower, int OutputCountUpper, List<Ingredient> Ingredients, string SourcePage);

internal sealed record Ingredient(int Count, string Name, int? Id);

// A vendor sweep's saved progress (see ScrapeVendorsAsync).
internal sealed class VendorProgress
{
    public List<string> Currencies { get; set; } = [];

    public HashSet<string> Done { get; set; } = [];

    public Dictionary<string, VendorItem> Items { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> SeenOffers { get; set; } = [];
}

internal sealed record ContainerContent(int ContainerId, string Container, int ItemId, string Item, int Quantity);

internal sealed record VendorItem(int? GameId, string Item, List<VendorOffer> Offers);

internal sealed record VendorOffer(string Vendor, int Quantity, List<CostComponent> Cost, string? Requirement);

// A price component: paid in `Value` of `Currency`. The currency is either a tradeable item (then ItemId is
// its /v2/items id) or an account currency (then CurrencyId is its /v2/currencies id). Coin sets CurrencyId.
internal sealed record CostComponent(int Value, string Currency, int? ItemId, int? CurrencyId);
