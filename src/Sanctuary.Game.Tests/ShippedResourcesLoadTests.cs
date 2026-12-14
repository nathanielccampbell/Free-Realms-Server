using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Game.Helpers;

namespace Sanctuary.Game.Tests;

/// <summary>
/// Loads the shipped <c>src/Resources</c> exactly as Login and Gateway do at startup. PR #70 passed every test yet
/// stopped both servers ("Collection 265 references an unknown item definition"), because no test ran this load.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ShippedResourcesLoadTests
{
    private sealed class ErrorLogger : ILogger<ResourceManager>
    {
        public List<string> Errors { get; } = [];
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                Errors.Add(formatter(state, exception));
            else if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    private static string FindShippedResources()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "Resources");
            if (File.Exists(Path.Combine(candidate, "Collections.json")) && File.Exists(Path.Combine(candidate, "Quests.json")))
                return candidate;
        }

        throw new DirectoryNotFoundException("src/Resources not found above the test output.");
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);

        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));

        foreach (var directory in Directory.GetDirectories(source))
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    }

    [TestMethod]
    public void ShippedResources_LoadLikeTheServersDo()
    {
        // ResourceManager reads "Resources" relative to the working directory. A copy keeps the load from touching
        // the source tree, and keeps this test away from the other tests' files in the test output.
        var root = Path.Combine(Path.GetTempPath(), "evergrove-resources-" + Guid.NewGuid().ToString("N"));
        CopyDirectory(FindShippedResources(), Path.Combine(root, ResourceManager.BaseDirectory));

        // The zone geometry is fetched at deploy time (tools/deploy/fetch-zone-geometry.sh) and isn't in the
        // repository; a developer may have fetched it, so the copy drops it to load what a fresh clone has.
        foreach (var geometry in new[] { "NavMeshes", "Terrain" })
        {
            var directory = Path.Combine(root, ResourceManager.BaseDirectory, geometry);

            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }

        var previous = Environment.CurrentDirectory;
        var logger = new ErrorLogger();
        ResourceManager? resourceManager = null;

        try
        {
            Environment.CurrentDirectory = root;
            resourceManager = new ResourceManager(logger);

            Assert.IsTrue(resourceManager.Load(), "The servers would refuse to start: " + string.Join(" | ", logger.Errors));
            Assert.AreEqual(20, resourceManager.RankLevels.MaxLevel, "Every job levels from 1 to 20.");

            // Pets bought for coins (Nate, 2026-10-29: the coin store keeps the pets upstream OSFR took out of it) are the
            // pets the Station Cash store hands out: each resolves to the model the pets system spawns.
            foreach (var restored in new[] { 2152, 2171, 2226 }) // Spaz, Dakota, Screech
                Assert.IsTrue(resourceManager.CoinStoreItems.ContainsKey(restored), $"Coin store pet {restored} is missing.");

            var coinStorePets = resourceManager.CoinStoreItems.Keys
                .Select(id => resourceManager.ClientItemDefinitions.TryGetValue(id, out var item) ? item : null)
                .OfType<Sanctuary.Packet.Common.ClientItemDefinition>()
                .Where(item => item.Type == ItemDefinitionHelper.PetItemType)
                .ToList();

            Assert.IsTrue(coinStorePets.Count >= 500, $"Only {coinStorePets.Count} pets in the coin store.");

            foreach (var pet in coinStorePets)
                Assert.IsTrue(PetHelper.TryGetModel(resourceManager, pet, out _), $"Coin store pet {pet.Id} has no pet model.");

            // The Marketplace's Hot New Items lists the bundles marked New (Nate, 2026-12-13: the newest additions: the
            // original game's January 2014 releases and everything Evergrove added). A New bundle with an item the client
            // has no definition for is never sent, so it would quietly drop off the list; seven of January 2014's are like that.
            var newBundles = resourceManager.Stores.Values
                .SelectMany(store => store.Bundles.Values)
                .Where(bundle => bundle.New)
                .ToList();

            Assert.IsTrue(newBundles.Count >= 20, $"Only {newBundles.Count} bundles are marked New.");

            foreach (var bundle in newBundles)
                Assert.IsTrue(bundle.Entries.All(entry => resourceManager.ClientItemDefinitions.ContainsKey(entry.MarketingItemId)),
                    $"New bundle {bundle.Id} holds an item without a definition, so the store never sends it.");

            // A Coin Shop tile with no icon image set is blank (Nate's playtest, 2026-12-14). 58 coin store items had no
            // icon and 16887 one whose set has no images in the client. 29 now use the set of the same creature or outfit;
            // 10 more, the closest animal's (Nate's choice: the cows the Shaggy Cow's, the toads the Ghostly Toad's...);
            // the other 20, with nothing close, are out of the Coin Shop until someone draws them.
            var pickedIcons = new Dictionary<int, int>
            {
                [16887] = 6815, [17547] = 8694, [17561] = 8726, [17562] = 8725, [17563] = 8727,
                [79391] = 7656, [79392] = 7656, [79393] = 7656, [79394] = 7657, [79395] = 7657, [79396] = 7657,
                [79397] = 7658, [79398] = 7658, [79399] = 7658, [79400] = 7659, [79401] = 7659, [79402] = 7659,
                [79403] = 7660, [79404] = 7660, [79405] = 7660,
                [17516] = 6923, [17518] = 6893, [17519] = 6893, [17533] = 6924, [17535] = 6892, [17539] = 6834,
                [17543] = 293, [68954] = 6916, [68969] = 6916,
                [2713] = 8746, [17523] = 7933, [17527] = 8629, [17532] = 6064, [17538] = 6869, [17552] = 6869,
                [17555] = 5944, [17558] = 6927, [17559] = 6927, [17560] = 6927,
            };

            foreach (var (itemId, iconSetId) in pickedIcons)
            {
                Assert.IsTrue(resourceManager.CoinStoreItems.ContainsKey(itemId), $"{itemId} is no longer in the coin store.");
                Assert.AreEqual(iconSetId, resourceManager.ClientItemDefinitions[itemId].Icon.Id, $"Item {itemId}'s icon.");
            }

            foreach (var hidden in new[] { 3067, 3068, 3069, 17524, 17525, 17526, 17528, 17534, 17540, 17541, 17542, 17545,
                17546, 17548, 17549, 17550, 17551, 17553, 17565, 17566 })
                Assert.IsFalse(resourceManager.CoinStoreItems.ContainsKey(hidden), $"{hidden} has no picture; it was taken out of the Coin Shop.");

            var iconlessCoinStoreItems = resourceManager.CoinStoreItems.Keys
                .Where(id => resourceManager.ClientItemDefinitions[id].Icon.Id == 0)
                .ToList();

            Assert.AreEqual(0, iconlessCoinStoreItems.Count, "Coin store items with no icon: " + string.Join(", ", iconlessCoinStoreItems));

            // The Gateway loads the zone geometry next. Without it the server still starts, with one warning.
            logger.Warnings.Clear();
            Assert.IsTrue(resourceManager.LoadZoneGeometry(), "The Gateway would refuse to start: " + string.Join(" | ", logger.Errors));
            Assert.AreEqual(0, resourceManager.NavMeshes.Count);
            Assert.AreEqual(0, resourceManager.Terrains.Count);
            Assert.AreEqual(1, logger.Warnings.Count, "Expected one warning: " + string.Join(" | ", logger.Warnings));
            StringAssert.Contains(logger.Warnings[0], "fetch-zone-geometry.sh");
        }
        finally
        {
            Environment.CurrentDirectory = previous;

            if (resourceManager is not null)
            {
                var watcher = (FileSystemWatcher?)typeof(ResourceManager)
                    .GetField("_fileSystemWatcher", BindingFlags.Instance | BindingFlags.NonPublic)?
                    .GetValue(resourceManager);
                watcher?.Dispose();
            }

            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
                // A zone file can still be open for a moment; the temp folder is cleaned up eventually anyway.
            }
        }
    }
}
