using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Core.Collections;
using Sanctuary.Game.Helpers;
using Sanctuary.Game.Resources;
using Sanctuary.Game.Store;
using Sanctuary.Packet.Common;

namespace Sanctuary.Game.Tests;

/// <summary>
/// The Coin Shop draws each tile once, from the definitions the client has when the page is built, so a player gets every
/// coin store definition once per login before opening it (Nate's playtest, 2026-12-13: blank tiles filled in only after
/// scrolling away and back).
/// </summary>
[TestClass]
public sealed class CoinStoreDefinitionPushTests
{
    private static List<List<int>> Drain(CoinStoreDefinitionPush push, IReadOnlyList<int> itemIds, ConcurrentSet<int> sent, int batchSize)
    {
        var batches = new List<List<int>>();

        while (push.IsRunning)
        {
            var batch = push.NextBatch(itemIds, sent, batchSize);

            if (batch.Count > 0)
                batches.Add(batch);
        }

        return batches;
    }

    [TestMethod]
    public void BeforeItStarts_NothingIsSent()
    {
        var push = new CoinStoreDefinitionPush();
        var sent = new ConcurrentSet<int>();

        Assert.IsFalse(push.IsRunning);
        Assert.AreEqual(0, push.NextBatch([1, 2, 3], sent).Count);
        Assert.AreEqual(0, sent.Count);
    }

    [TestMethod]
    public void EveryItem_IsSentOnce_InOrder_SkippingOnesARequestSent()
    {
        var itemIds = Enumerable.Range(1, 10).ToArray();
        var push = new CoinStoreDefinitionPush();
        var sent = new ConcurrentSet<int>();

        // A definition request answered before the push reached these.
        sent.TryAdd(4);
        sent.TryAdd(5);

        push.Start();
        var batches = Drain(push, itemIds, sent, batchSize: 3);

        CollectionAssert.AreEqual(new[] { 1, 2, 3, 6, 7, 8, 9, 10 }, batches.SelectMany(batch => batch).ToArray());
        Assert.IsTrue(batches.All(batch => batch.Count <= 3));
        Assert.AreEqual(10, sent.Count);
        Assert.IsFalse(push.IsRunning, "The push should finish once every item has been looked at.");
        Assert.AreEqual(0, push.NextBatch(itemIds, sent, 3).Count);
    }

    [TestMethod]
    public void ALogin_PushesOnce_EvenIfStartedAgain()
    {
        var push = new CoinStoreDefinitionPush();
        var sent = new ConcurrentSet<int>();

        push.Start();
        Assert.AreEqual(2, push.NextBatch([1, 2, 3, 4], sent, 2).Count);

        // A second zone entry in the same login starts it again: it carries on, not from the beginning.
        push.Start();
        CollectionAssert.AreEqual(new[] { 3, 4 }, push.NextBatch([1, 2, 3, 4], sent, 2));
        Assert.IsFalse(push.IsRunning);

        push.Start();
        Assert.IsFalse(push.IsRunning);
    }

    private static string FindResourcesDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "Resources");
            if (File.Exists(Path.Combine(candidate, "CoinStoreItems.json")))
                return candidate;
        }

        throw new DirectoryNotFoundException("src/Resources not found above the test output.");
    }

    [TestMethod]
    public void TheShippedCoinStore_IsPushedWhole_InBatchesUnderThePacingLimit()
    {
        var resources = FindResourcesDirectory();

        var coinStoreItems = new CoinStoreItemCollection(NullLogger.Instance);
        Assert.IsTrue(coinStoreItems.Load(Path.Combine(resources, "CoinStoreItems.json")));

        var clientItemDefinitions = new ClientItemDefinitionCollection(NullLogger.Instance);
        Assert.IsTrue(clientItemDefinitions.Load(Path.Combine(resources, "ClientItemDefinitions.json")));

        Assert.AreEqual(coinStoreItems.Count, coinStoreItems.ItemIdsInFileOrder.Count);
        Assert.AreEqual(coinStoreItems.Count, coinStoreItems.ItemIdsInFileOrder.Distinct().Count());

        var push = new CoinStoreDefinitionPush();
        var sent = new ConcurrentSet<int>();

        push.Start();
        var batches = Drain(push, coinStoreItems.ItemIdsInFileOrder, sent, CoinStoreDefinitionPush.BatchSize);

        Assert.AreEqual(coinStoreItems.Count, batches.Sum(batch => batch.Count));
        Assert.AreEqual((coinStoreItems.Count + CoinStoreDefinitionPush.BatchSize - 1) / CoinStoreDefinitionPush.BatchSize, batches.Count);

        var largest = 0;

        foreach (var batch in batches)
        {
            var definitions = batch
                .Select(id => clientItemDefinitions.TryGetValue(id, out var definition) ? definition : null)
                .OfType<ClientItemDefinition>()
                .ToList();

            Assert.AreEqual(batch.Count, definitions.Count, "A coin store item has no definition.");

            largest = Math.Max(largest, ItemDefinitionHelper.CreateItemDefinitionsPacket(definitions).Payload.Length);
        }

        // One batch fits under the backlog the push waits for, so a batch never sits far above it.
        Assert.IsTrue(largest < CoinStoreDefinitionPush.MaxPendingBytes, $"The largest batch is {largest} bytes.");
    }
}
