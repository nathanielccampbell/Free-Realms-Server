using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Game.Resources;
using Sanctuary.Game.Resources.Definitions;
using Sanctuary.Packet.Common;

namespace Sanctuary.Game.Tests;

/// <summary>
/// The Rare and Elite Exploration collections, taken from the 2014 SendSelf capture, and the coins that fill them.
/// Every coin spawn names the entry it ticks; a character collects each entry once and pays nothing.
/// </summary>
[TestClass]
public sealed class ExplorationCollectionTests
{
    // Collection id -> (coin pool region, entry count, reward item ids). Ids, counts and rewards are the capture's;
    // the regions are the wiki's and match the capture's region icons. The four Wilds quarters share Sanctuary's
    // coin model, so their coins live in the sanctuary pool. Three rewards are the fixed-colour version of the
    // capture's dyeable item, in its set's colour (EveryClothingReward_HasAColourOfItsOwn): 265, 270 and 273.
    private static readonly Dictionary<int, (string Region, int Entries, int[] Rewards)> Rare = new()
    {
        [265] = ("snowhill", 5, [18022]),
        [266] = ("sanctuary", 6, [17460]),
        [267] = ("seaside", 5, [17300]),
        [268] = ("blackspore", 5, [17370]),
        [269] = ("briarwood", 5, [18219]),
        [270] = ("wugachug", 3, [18243]),
        [271] = ("merry-vale", 3, [17210]),
        [272] = ("shrouded-glade", 3, [15322, 17820]),
        [273] = ("sanctuary", 5, [17146]),
        [274] = ("sanctuary", 5, [17271]),
        [275] = ("sanctuary", 5, [15248, 17786]),
        [276] = ("sanctuary", 5, [15281, 17932]),

        // Not in the capture: names from a video of a completed collections window (2026-10-12). Its reward is
        // shown only as a picture, so none is granted yet.
        [9001] = ("sunstone-valley", 8, [])
    };

    private static readonly Dictionary<int, (string Region, int Entries, int[] Rewards)> Elite = new()
    {
        [284] = ("snowhill", 8, [70341]),
        [285] = ("wugachug", 5, [70342]),
        [286] = ("shrouded-glade", 5, [70343]),
        [287] = ("briarwood", 8, [70344]),
        [288] = ("blackspore", 8, [70345]),
        [289] = ("seaside", 8, [70346]),
        [290] = ("merry-vale", 5, [70347]),
        [291] = ("sanctuary", 8, [70348]),
        [309] = ("sacred-grove", 8, [70349]),
        [9002] = ("sunstone-valley", 8, [])
    };

    // Entries no coin stands for (docs/research/exploration-collections.md): all eight Sacred Grove Elite (that hub
    // isn't in our world). Sunstone Valley's eighth coins, one Rare and one Elite, stand where
    // upstream OSFR's npcs 36196 and 36199 do (merged 2026-10-28).
    private static readonly int[] EntriesWithoutACoin =
        [2170, 2171, 2172, 2173, 2174, 2175, 2176, 2177];

    private static string FindSourcePath(params string[] relativePath)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine([directory.FullName, .. relativePath]);

            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"src/{string.Join('/', relativePath)} not found above the test output.");
    }

    private static CollectionDefinitionCollection LoadCollections()
    {
        var collections = new CollectionDefinitionCollection(NullLogger.Instance);
        Assert.IsTrue(collections.Load(FindSourcePath("Resources", "Collections.json")));
        return collections;
    }

    private static CollectionNodeSpawnDefinitionCollection LoadSpawns()
    {
        var spawns = new CollectionNodeSpawnDefinitionCollection(NullLogger.Instance);
        var resources = Path.GetDirectoryName(FindSourcePath("Resources", "CollectionNodePools.json"))!;
        Assert.IsTrue(spawns.Load(Path.Combine(resources, "CollectionNodeSpawns")));
        return spawns;
    }

    private static IEnumerable<CollectionNodeSpawnDefinition> CoinSpawns(CollectionNodeSpawnDefinitionCollection spawns)
    {
        return spawns.Values.Where(spawn => spawn.Pool.Contains("-exploration-coins-", StringComparison.Ordinal));
    }

    private static (string Region, string Kind) PoolOf(CollectionNodeSpawnDefinition spawn)
    {
        var separator = spawn.Pool.LastIndexOf("-exploration-coins-", StringComparison.Ordinal);
        return (spawn.Pool[..separator], spawn.Pool[(separator + "-exploration-coins-".Length)..]);
    }

    [TestMethod]
    public void Collections_HoldEveryExplorationCollectionFromTheCapture()
    {
        var collections = LoadCollections();
        var items = new ClientItemDefinitionCollection(NullLogger.Instance);
        Assert.IsTrue(items.Load(FindSourcePath("Resources", "ClientItemDefinitions.json")));

        foreach (var (id, expected) in Rare.Concat(Elite))
        {
            Assert.IsTrue(collections.TryGetValue(id, out var collection), $"Collection {id} is missing.");
            Assert.AreEqual(1, collection.CategoryId, $"Collection {id} isn't in the exploration category.");
            Assert.AreEqual(expected.Entries, collection.Entries.Count, $"Collection {id} has the wrong entry count.");
            Assert.IsTrue(collection.Entries.All(entry => entry.IsDirect), $"Collection {id} has an item-based entry.");
            CollectionAssert.AreEqual(expected.Rewards, collection.RewardItemIds, $"Collection {id} rewards the wrong items.");
            Assert.AreEqual(0, collection.RewardCoins, $"Collection {id} pays coins.");

            foreach (var itemId in collection.RewardItemIds)
                Assert.IsTrue(items.ContainsKey(itemId), $"Collection {id} rewards unknown item {itemId}.");
        }
    }

    [TestMethod]
    public void EveryClothingReward_HasAVersionForBoysAndGirls()
    {
        // The capture's rewards are the boys' items; a girl gets the twin with the same name, colour and trade rules
        // (Ariel, 2026-10-13: the boys-only Traveler's Boots and Seeker's Hat couldn't be worn).
        var items = new ClientItemDefinitionCollection(NullLogger.Instance);
        Assert.IsTrue(items.Load(FindSourcePath("Resources", "ClientItemDefinitions.json")));

        foreach (var collection in LoadCollections().Values)
        {
            foreach (var gender in new[] { 1, 2 })
            {
                foreach (var itemId in collection.RewardItemIdsFor(gender))
                {
                    Assert.IsTrue(items.TryGetValue(itemId, out var item), $"Collection {collection.Id} rewards unknown item {itemId}.");

                    var fitted = items.ForGender(item, gender);

                    Assert.IsTrue(fitted.GenderUsage is 0 || fitted.GenderUsage == gender,
                        $"Collection {collection.Id}'s reward {itemId} has no version for gender {gender}.");
                }
            }
        }

        Assert.AreEqual(15783, items.ForGender(items[17300], 2).Id, "Traveler's Boots, girls' version in the same colour.");
        Assert.AreEqual(17300, items.ForGender(items[17300], 1).Id);
    }

    [TestMethod]
    public void EveryClothingReward_HasAColourOfItsOwn()
    {
        // A dyeable item's icon tint (227 or 228, the first of the client's dye groups) is a placeholder, and the
        // capture's Seeker's Pants, Traveler's Shirt and Tank Top, and Pathfinder's Pants and Capris were dyeable:
        // they came out bright red (Ariel, 2026-10-27). Rewards are the fixed-colour versions in their set's colour,
        // as the rest of each set is (Traveler's 234, Seeker's 243, Pathfinder's 237).
        var items = new ClientItemDefinitionCollection(NullLogger.Instance);
        Assert.IsTrue(items.Load(FindSourcePath("Resources", "ClientItemDefinitions.json")));

        foreach (var collection in LoadCollections().Values)
        {
            foreach (var gender in new[] { 1, 2 })
            {
                foreach (var itemId in collection.RewardItemIdsFor(gender))
                {
                    var fitted = items.ForGender(items[itemId], gender);

                    Assert.IsFalse(fitted.IsTintable, $"Collection {collection.Id} gives dyeable item {fitted.Id} (gender {gender}).");
                    Assert.AreEqual(items[itemId].Icon.TintId, fitted.Icon.TintId,
                        $"Collection {collection.Id}'s reward {itemId} changes colour for gender {gender}.");
                }
            }
        }

        var sanctuary = LoadCollections()[266];

        // No girls' Pathfinder's Boots come in the set's yellow (237); sunrise orange (231) is the nearest. Picking
        // the first girls' version instead gave a red pair (Ariel, 2026-10-27).
        CollectionAssert.AreEqual(new[] { 15762 }, sanctuary.RewardItemIdsFor(2));
        Assert.AreEqual(231, items[15762].Icon.TintId);
    }

    [TestMethod]
    public void BookPreview_ShowsTheRewardForThePlayersGender()
    {
        // Ariel's book still showed the boys' Traveler's Boots after the grant was fixed (2026-10-13).
        var items = new ClientItemDefinitionCollection(NullLogger.Instance);
        Assert.IsTrue(items.Load(FindSourcePath("Resources", "ClientItemDefinitions.json")));
        var seaside = LoadCollections()[267];

        ClientItemDefinition? Fitted(int id, int gender) => items.TryGetValue(id, out var item) ? items.ForGender(item, gender) : null;

        var girls = seaside.CreateClientCollection(1, Sanctuary.Game.Collections.CollectionProgress.Empty, id => Fitted(id, 2), 2);
        var boys = seaside.CreateClientCollection(1, Sanctuary.Game.Collections.CollectionProgress.Empty, id => Fitted(id, 1), 1);

        Assert.AreEqual(items[15783].NameId, girls.Reward.NameId);
        Assert.AreEqual(items[15783].Icon.Id, girls.Reward.IconId, "The girls' Traveler's Boots.");
        Assert.AreEqual(items[17300].Icon.Id, boys.Reward.IconId, "The boys' Traveler's Boots.");

        // The tooltip reads the entry's item id, not its picture.
        Assert.AreEqual(15783, girls.Reward.Entries.OfType<RewardBundleEntryItem>().Single().DefinitionId);
        Assert.AreEqual(17300, boys.Reward.Entries.OfType<RewardBundleEntryItem>().Single().DefinitionId);
    }

    [TestMethod]
    public void EveryCoin_TicksOneEntryOfItsRegionsCollection()
    {
        var collections = LoadCollections();
        var spawns = LoadSpawns();
        var seen = new Dictionary<int, int>();

        foreach (var spawn in CoinSpawns(spawns).Where(spawn => spawn.HasCollectionEntry))
        {
            var (region, kind) = PoolOf(spawn);

            Assert.IsTrue(collections.TryGetEntry(spawn.CollectionEntryId, out var match),
                $"Coin {spawn.Id} names unknown entry {spawn.CollectionEntryId}.");
            Assert.IsTrue(match.Entry.IsDirect, $"Coin {spawn.Id} names an item-based entry.");
            Assert.IsFalse(seen.TryGetValue(spawn.CollectionEntryId, out var other),
                $"Coins {other} and {spawn.Id} both tick entry {spawn.CollectionEntryId}.");
            seen[spawn.CollectionEntryId] = spawn.Id;

            var table = kind == "rare" ? Rare : Elite;
            Assert.IsTrue(table.TryGetValue(match.Definition.Id, out var expected),
                $"Coin {spawn.Id} ({kind}) ticks collection {match.Definition.Id}, which is not a {kind} collection.");
            Assert.AreEqual(expected.Region, region,
                $"Coin {spawn.Id} in {region} ticks collection {match.Definition.Id}, which belongs to {expected.Region}.");
        }

        Assert.AreEqual(126, seen.Count, "The number of coins with an entry changed.");
    }

    [TestMethod]
    [DataRow(2112, 2041, "Hollow Hiding Hole")]
    [DataRow(2115, 2039, "Between Ninjas And Graveyards")]
    [DataRow(2116, 2040, "Top Tier Mining Excavation")]
    [DataRow(2118, 2043, "A Relic View")]
    [DataRow(2119, 2042, "Upon Shattered History")]
    [DataRow(2120, 2044, "Branching Out")]
    [DataRow(2121, 2045, "Splortata's Timeout Spot")]
    [DataRow(4493, 2038, "Oberyn's Broken Home")]
    [DataRow(4436, 1950, "Smitty's Hiding Place")]
    [DataRow(4439, 1935, "Beyond the Springs")]
    [DataRow(4435, 1948, "Perry's Lookout")]
    [DataRow(4443, 1949, "Penguin Point")]
    [DataRow(4434, 2018, "Perry's Hideaway")]
    [DataRow(4437, 2017, "Miner Difficulties")]
    [DataRow(4438, 2016, "Hot Hangout")]
    [DataRow(4440, 2019, "Between Rocks And Trees")]
    [DataRow(4441, 2014, "Penguin Path")]
    [DataRow(4442, 2013, "Beyond the Nameless Peak")]
    [DataRow(4444, 2015, "Leafy Retreat")]
    [DataRow(4494, 2012, "Melted Corner")]
    [DataRow(4495, 1947, "Between the Peaks")]
    [DataRow(2483, 1936, "Break my Fall")]
    [DataRow(2481, 1951, "Darvon's Spot")]
    [DataRow(2482, 1952, "Break Free")]
    [DataRow(4496, 1953, "Pixiewood Mist")]
    [DataRow(4497, 1954, "A Royal Way In")]
    [DataRow(2473, 1955, "Over the Rainbow")]
    [DataRow(2474, 2060, "Spying On The Warriors")]
    [DataRow(2475, 2059, "Sunset Cliffs")]
    [DataRow(2476, 2062, "Shallow Water")]
    [DataRow(2477, 2063, "Tree Cover")]
    [DataRow(2478, 2064, "Left Falls")]
    [DataRow(2479, 2061, "Up The Palace Walls")]
    [DataRow(2480, 2065, "Darvon's Hook")]
    [DataRow(2484, 2066, "A Small Cell")]
    [DataRow(4421, 1966, "A Place to Pond-er")]
    [DataRow(4422, 1939, "Gather Round the Campfire")]
    [DataRow(4423, 1965, "Scouting the Pathway")]
    [DataRow(4424, 1967, "Spore Falls")]
    [DataRow(4425, 1964, "Xandril's Nook")]
    [DataRow(2303, 1971, "A Sunny Harvest")]
    [DataRow(2304, 1941, "Rooted Grip")]
    [DataRow(2306, 1970, "Under the Over")]
    [DataRow(2302, 2056, "Party Tent")]
    [DataRow(2305, 2057, "I Stand Alone")]
    [DataRow(2307, 2055, "Up The Tree")]
    [DataRow(2308, 2058, "24 Hour Shade")]
    [DataRow(2309, 2054, "A Hilly Hiding Place")]
    [DataRow(2103, 1940, "Two Trees")]
    [DataRow(2104, 1969, "Snowy Peaks")]
    [DataRow(2106, 1968, "The Ledge of Relaxation")]
    [DataRow(2105, 2022, "Wugachug Lookout")]
    [DataRow(2107, 2021, "Rabbit Rinsing")]
    [DataRow(2108, 2020, "Pine For Cover")]
    [DataRow(2109, 2023, "Stage Presence")]
    [DataRow(2110, 2024, "Wugachug Spy Spot")]
    [DataRow(4477, 1943, "Wildwood Shroud")]
    [DataRow(4480, 1974, "Pixiewood Stare")]
    [DataRow(4474, 1975, "Serpent's Climb")]
    [DataRow(4478, 1977, "Peace of Mind")]
    [DataRow(4479, 1976, "Atop Spore Flow")]
    [DataRow(4467, 1978, "Spying on Bandits")]
    [DataRow(4471, 1980, "Ancient Dig Site")]
    [DataRow(4465, 1979, "Towering the Toll")]
    [DataRow(4473, 1944, "Shepherd's Watch")]
    [DataRow(4470, 1981, "Tent Dent")]
    [DataRow(4492, 1945, "Troll Scope")]
    [DataRow(4491, 1982, "Perfect Robgoblin View")]
    [DataRow(4489, 1983, "Rushing Twin Falls")]
    [DataRow(4488, 1985, "Swimmer's Haven")]
    [DataRow(4490, 1984, "Rocking the River")]
    [DataRow(4481, 1946, "Tin Man's Nest")]
    [DataRow(4485, 1987, "A Path Less Traveled")]
    [DataRow(4482, 1988, "Merry Notch")]
    [DataRow(4484, 1989, "Gazing Beyond")]
    [DataRow(4498, 1986, "Bridge View")]
    public void CoinsCheckedInGame_TickTheEntryNamedForTheirPlace(int coinId, int entryId, string place)
    {
        // Ariel collected every Blackspore Elite and Briarwood Rare coin on 2026-10-20 (Snowhill on 2026-10-21, Sanctuary on 2026-10-24, Merry Vale, Wugachug and the Wilds on 2026-10-27) and named each coin's place from
        // the original game's guides. The coins had been paired with entries by id order, which put five of them one
        // place off and left Oberyn's Broken Home without a coin.
        Assert.IsTrue(LoadSpawns().TryGetValue(coinId, out var spawn), $"No coin {coinId} ({place}).");
        Assert.AreEqual(entryId, spawn.CollectionEntryId, $"Coin {coinId} is at {place}.");
    }

    [TestMethod]
    public void EveryEntry_HasACoinExceptTheKnownGaps()
    {
        var collections = LoadCollections();
        var spawns = LoadSpawns();
        var entriesWithCoins = CoinSpawns(spawns).Select(spawn => spawn.CollectionEntryId).ToHashSet();

        var missing = Rare.Keys.Concat(Elite.Keys)
            .SelectMany(id => collections[id].Entries)
            .Where(entry => !entriesWithCoins.Contains(entry.Id))
            .Select(entry => entry.Id)
            .Order()
            .ToArray();

        CollectionAssert.AreEqual(EntriesWithoutACoin, missing,
            "Entries without a coin: " + string.Join(", ", missing));
    }

    [TestMethod]
    public void NewPlayer_IsSentEveryCollection_IncludingOneWithEightEntries()
    {
        // The collections window reads eight entry columns per collection, and the client makes only as many
        // columns as the longest collection it was sent. A player sent only five-entry collections got a Lua error
        // and a window that couldn't be closed (CollectionsBrowser.lua:134, 2026-10-12).
        var collections = LoadCollections();

        var sent = collections.CreateClientCollections(1, Sanctuary.Game.Collections.CollectionProgress.Empty, _ => null);

        Assert.AreEqual(collections.Count, sent.Count);
        Assert.IsTrue(sent.Max(collection => collection.Entries.Count) >= 8);
    }

    [TestMethod]
    public void EveryCoin_HasAnEntry()
    {
        var withoutEntry = CoinSpawns(LoadSpawns()).Where(spawn => !spawn.HasCollectionEntry).Select(spawn => spawn.Id);

        Assert.AreEqual(0, withoutEntry.Count(), "Coins without a collection entry: " + string.Join(", ", withoutEntry));
    }

    [TestMethod]
    public void SpawnFiles_KeepTheEntryIdWhenRewritten()
    {
        var spawns = LoadSpawns();
        var coin = CoinSpawns(spawns).First(spawn => spawn.HasCollectionEntry);

        var json = System.Text.Json.JsonSerializer.Serialize(coin);
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<CollectionNodeSpawnDefinition>(json)!;

        Assert.AreEqual(coin.CollectionEntryId, roundTrip.CollectionEntryId);
        Assert.IsFalse(System.Text.Json.JsonSerializer.Serialize(new CollectionNodeSpawnDefinition { Id = 1 })
            .Contains("CollectionEntryId", StringComparison.Ordinal), "Nodes without an entry shouldn't gain the field on save.");
    }

    [TestMethod]
    public void Loader_RejectsAnEntryIdSharedByTwoCollections()
    {
        var path = Path.Combine(Path.GetTempPath(), $"collections-{Guid.NewGuid():N}.json");
        File.WriteAllText(path,
            "[{\"Id\":1,\"NameId\":1,\"CategoryId\":1,\"Entries\":[{\"Id\":7}]}," +
            "{\"Id\":2,\"NameId\":2,\"CategoryId\":1,\"Entries\":[{\"Id\":7}]}]");

        try
        {
            var collections = new CollectionDefinitionCollection(NullLogger.Instance);
            Assert.IsFalse(collections.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
