using System;
using System.Collections.Generic;

using Evergrove.Packets;

using Sanctuary.Core.IO;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;

namespace Sanctuary.Game.Store;

/// <summary>
/// The answer to the client's request for the contents of Station Cash bundles: the bundles' item definitions, then
/// the response naming the bundles, in that order (<see cref="Packets"/>).
/// </summary>
/// <remarks>
/// The client keeps a set of bundles whose contents it hasn't got, and its store search ("Initializing Searching
/// Engine...") starts only once that set is empty. It takes a bundle out of the set only while it handles the
/// response, and only if every item of the bundle already has a definition (FreeRealms.exe: the opcode 28 handler,
/// FUN_00b40050 to FUN_00c3b720 and FUN_00c36f80; nothing checks the set again when definitions arrive later). The
/// response used to go first, so nearly every bundle stayed in the set and the search never started.
/// </remarks>
public sealed class StoreBundleContentReply
{
    private StoreBundleContentReply(List<ClientItemDefinition> definitions, PacketInGamePurchaseStoreBundleContentResponse response)
    {
        Definitions = definitions;
        Response = response;

        List<ISerializablePacket> packets = [];

        // No definitions (all unknown): the response still goes, as the client stops waiting on a bundle only then.
        if (definitions.Count > 0)
        {
            using var writer = new PacketWriter();

            writer.Write(definitions);

            packets.Add(new PlayerUpdatePacketItemDefinitions { Payload = writer.Buffer });
        }

        packets.Add(response);

        Packets = packets;
    }

    /// <summary>The definitions sent, each once, in the order the request names them.</summary>
    public IReadOnlyList<ClientItemDefinition> Definitions { get; }

    public PacketInGamePurchaseStoreBundleContentResponse Response { get; }

    /// <summary>What to send, in this order: the definitions (if any), then the response.</summary>
    public IReadOnlyList<ISerializablePacket> Packets { get; }

    /// <param name="request">The client's request.</param>
    /// <param name="definitionFor">The definition to send for an item id, or <c>null</c> for an unknown one.</param>
    public static StoreBundleContentReply Build(InGamePurchaseStoreBundleContentRequest request,
        Func<int, ClientItemDefinition?> definitionFor)
    {
        var response = new PacketInGamePurchaseStoreBundleContentResponse();

        List<ClientItemDefinition> definitions = [];
        HashSet<int> itemIds = [];

        foreach (var bundle in request.Bundles)
        {
            response.Responses.Add(new PacketInGamePurchaseStoreBundleContentResponse.ResponseData
            {
                StoreId = bundle.StoreId,
                BundleId = bundle.StoreBundleId,
            });

            foreach (var itemId in bundle.ItemDefinitionIds)
            {
                // An item two bundles share needs its definition once.
                if (!itemIds.Add(itemId))
                    continue;

                if (definitionFor(itemId) is { } definition)
                    definitions.Add(definition);
            }
        }

        return new StoreBundleContentReply(definitions, response);
    }
}
