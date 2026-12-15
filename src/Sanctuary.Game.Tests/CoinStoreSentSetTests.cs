using System;
using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Sanctuary.Game.Tests;

/// <summary>
/// A player's set of coin store definitions already sent is kept for the whole login. Only coin store items go in it:
/// the push sends nothing else, and a client that asks for every other definition would otherwise grow it by about
/// 41,000 ids. <c>ItemDefinitionHelper.SendItemDefinition</c> needs a <c>Player</c>, which a test can't build, so this
/// reads its source.
/// </summary>
[TestClass]
public class CoinStoreSentSetTests
{
    private static string FindSource()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Sanctuary.Game", "Helpers", "ItemDefinitionHelper.cs")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("src not found above the test output.");
    }

    [TestMethod]
    public void SendItemDefinitionAddsOnlyCoinStoreItemsToTheSentSet()
    {
        var source = File.ReadAllText(Path.Combine(FindSource(), "Sanctuary.Game", "Helpers", "ItemDefinitionHelper.cs")).Replace("\r\n", "\n");

        StringAssert.Contains(source,
            "if (resourceManager.CoinStoreItems.ContainsKey(clientItemDefinition.Id))\n            player.SentCoinStoreItemDefinitionIds.TryAdd(clientItemDefinition.Id);");
        Assert.AreEqual(source.IndexOf("SentCoinStoreItemDefinitionIds.TryAdd", StringComparison.Ordinal),
            source.LastIndexOf("SentCoinStoreItemDefinitionIds.TryAdd", StringComparison.Ordinal), "one add, the guarded one");
    }

    [TestMethod]
    public void ABundleContentRequestLogsItsUnknownIdsOnce()
    {
        var source = File.ReadAllText(Path.Combine(FindSource(), "Sanctuary.Gateway", "Handlers", "PacketBaseInGamePurchase",
            "PacketInGamePurchaseStoreBundleContentRequestHandler.cs")).Replace("\r\n", "\n");

        var build = source.IndexOf("StoreBundleContentReply.Build(", StringComparison.Ordinal);
        var buildEnd = source.IndexOf("});", build, StringComparison.Ordinal);

        Assert.IsTrue(build > 0 && buildEnd > build);
        Assert.IsFalse(source[build..buildEnd].Contains("_logger.", StringComparison.Ordinal), "nothing is logged per id");
        StringAssert.Contains(source[buildEnd..], "if (unknownIds > 0)\n            _logger.LogWarning(");
    }
}
