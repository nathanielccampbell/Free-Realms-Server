using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Game.Store;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;

namespace Sanctuary.Game.Tests;

/// <summary>
/// The Station Cash store's search stayed on "Initializing Searching Engine..." for ever: the client takes a bundle
/// off its waiting list only while handling the content response, and only if every item of the bundle already has a
/// definition. The server sent the response before the definitions.
/// </summary>
[TestClass]
public sealed class StoreBundleContentReplyTests
{
    private static PacketInGamePurchaseStoreBundleContentRequest Request(params (int BundleId, int[] Items)[] bundles)
    {
        var request = new PacketInGamePurchaseStoreBundleContentRequest();

        foreach (var (bundleId, items) in bundles)
        {
            request.Requests.Add(new PacketInGamePurchaseStoreBundleContentRequest.RequestData
            {
                StoreId = 1,
                BundleId = bundleId,
                MarketingItemIds = [.. items]
            });
        }

        return request;
    }

    private static ClientItemDefinition? Known(int itemId) => itemId < 1000 ? new ClientItemDefinition { Id = itemId } : null;

    /// <summary>
    /// The client's side, as FreeRealms.exe does it: definitions go into its cache as they arrive; a response clears
    /// each named bundle whose items are all cached by then. Returns the bundles still waiting.
    /// </summary>
    private static HashSet<int> Client(StoreBundleContentReply reply, PacketInGamePurchaseStoreBundleContentRequest request)
    {
        var waiting = request.Requests.Select(bundle => bundle.BundleId).ToHashSet();
        var items = request.Requests.ToDictionary(bundle => bundle.BundleId, bundle => bundle.MarketingItemIds);
        HashSet<int> cache = [];

        foreach (var packet in reply.Packets)
        {
            if (packet is PlayerUpdatePacketItemDefinitions)
            {
                cache.UnionWith(reply.Definitions.Select(definition => definition.Id));
            }
            else if (packet is PacketInGamePurchaseStoreBundleContentResponse response)
            {
                foreach (var answered in response.Responses)
                {
                    if (items[answered.BundleId].All(cache.Contains))
                        waiting.Remove(answered.BundleId);
                }
            }
        }

        return waiting;
    }

    [TestMethod]
    public void Definitions_GoBeforeTheResponse_SoTheClientClearsEveryBundleInOnePass()
    {
        var request = Request((10, [1, 2]), (11, [2, 3]));

        var reply = StoreBundleContentReply.Build(request, Known);

        Assert.AreEqual(2, reply.Packets.Count);
        Assert.IsInstanceOfType<PlayerUpdatePacketItemDefinitions>(reply.Packets[0]);
        Assert.AreSame(reply.Response, reply.Packets[1], "The response goes last.");
        Assert.AreEqual(0, Client(reply, request).Count, "Both bundles leave the client's waiting list.");
    }

    [TestMethod]
    public void TheResponse_NamesEveryBundle_AndASharedItemIsSentOnce()
    {
        var reply = StoreBundleContentReply.Build(Request((10, [1, 2]), (11, [2, 3])), Known);

        CollectionAssert.AreEqual(new[] { 10, 11 }, reply.Response.Responses.Select(answer => answer.BundleId).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, reply.Definitions.Select(definition => definition.Id).ToArray());
    }

    [TestMethod]
    public void WithNoKnownItem_TheResponseStillGoes()
    {
        var reply = StoreBundleContentReply.Build(Request((10, [5000])), Known);

        Assert.AreEqual(1, reply.Packets.Count, "No definitions packet.");
        Assert.AreSame(reply.Response, reply.Packets[0], "The client stops waiting on a bundle only on a response.");
    }
}
