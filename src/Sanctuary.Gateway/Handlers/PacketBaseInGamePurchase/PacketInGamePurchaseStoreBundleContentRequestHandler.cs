using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Sanctuary.Core.IO;
using Sanctuary.Game;
using Sanctuary.Game.Helpers;
using Sanctuary.Game.Store;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class PacketInGamePurchaseStoreBundleContentRequestHandler
{
    // The client asks for the contents of two bundles at a time at most, and no bundle holds more than 16 items
    // (StoreBundles.json), so a request naming more items than this is made up, to make the server look up and send a
    // definition for every id in it.
    private const int MaxMarketingItemIdsPerRequest = 256;

    private static ILogger _logger = null!;
    private static IResourceManager _resourceManager = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PacketBaseInGamePurchaseHandler));

        _resourceManager = serviceProvider.GetRequiredService<IResourceManager>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!PacketInGamePurchaseStoreBundleContentRequest.TryDeserialize(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(PacketInGamePurchaseStoreBundleContentRequest));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(PacketInGamePurchaseStoreBundleContentRequest), packet);

        if (packet.Requests.Sum(request => request.MarketingItemIds.Count) > MaxMarketingItemIdsPerRequest)
            return true;

        // Definitions first, then the response: the client counts a bundle's contents as arrived only if they are
        // already there when it handles the response (StoreBundleContentReply).
        // Ids the server doesn't know are counted and logged once for the packet: a line each would let one packet
        // write 256.
        var unknownIds = 0;
        var firstUnknownId = 0;

        var reply = StoreBundleContentReply.Build(packet, itemId =>
        {
            if (!_resourceManager.ClientItemDefinitions.TryGetValue(itemId, out var clientItemDefinition))
            {
                if (unknownIds++ == 0)
                    firstUnknownId = itemId;

                return null;
            }

            return ItemDefinitionHelper.GetPlayerItemDefinition(connection.Player, _resourceManager, clientItemDefinition);
        });

        if (unknownIds > 0)
            _logger.LogWarning("{connection} asked for {count} unknown item definitions in one bundle content request (the first: {id}).", connection, unknownIds, firstUnknownId);

        foreach (var replyPacket in reply.Packets)
            connection.SendTunneled(replyPacket);

        return true;
    }
}