using System.Collections.Generic;
using System.Linq;

using Sanctuary.Core.IO;
using Sanctuary.Game.Entities;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;

namespace Sanctuary.Game.Helpers;

public static class ItemDefinitionHelper
{
    public const int PetItemType = 2;
    public const int PetClothingItemType = 3;
    public const int PetUtilityItemType = 4;
    public const int MountItemType = 19;

    private const int NoPurchasesLeftMaxStackSize = 0;

    public static ClientItemDefinition GetPlayerItemDefinition(Player player, IResourceManager resourceManager, ClientItemDefinition clientItemDefinition)
    {
        if (clientItemDefinition.Type != MountItemType
            || clientItemDefinition.MaxStackSize <= NoPurchasesLeftMaxStackSize
            || player.Mounts.Count(mount => mount.Definition == clientItemDefinition.Param1) < clientItemDefinition.MaxStackSize
            || HasTintChoice(resourceManager, clientItemDefinition))
            return clientItemDefinition;

        var playerItemDefinition = clientItemDefinition.Clone();

        playerItemDefinition.MaxStackSize = NoPurchasesLeftMaxStackSize;

        return playerItemDefinition;
    }

    /// <summary>A packet carrying <paramref name="clientItemDefinitions"/> as they are, for the client's definition cache.</summary>
    public static PlayerUpdatePacketItemDefinitions CreateItemDefinitionsPacket(List<ClientItemDefinition> clientItemDefinitions)
    {
        using var writer = new PacketWriter();

        writer.Write(clientItemDefinitions);

        return new PlayerUpdatePacketItemDefinitions { Payload = writer.Buffer };
    }

    public static void SendItemDefinition(Player player, IResourceManager resourceManager, ClientItemDefinition clientItemDefinition)
    {
        using var writer = new PacketWriter();

        GetPlayerItemDefinition(player, resourceManager, clientItemDefinition).Serialize(writer);

        var playerUpdatePacketItemDefinitionRequest = new PlayerUpdatePacketItemDefinitionRequest
        {
            Id = clientItemDefinition.Id,
            Payload = writer.Buffer
        };

        player.SendTunneled(playerUpdatePacketItemDefinitionRequest);

        // The client holds this version now; the coin store push mustn't replace it with an older one. Only coin store
        // items: the push sends nothing else, and a client asking for every other definition would grow the set by
        // about 41,000 ids.
        if (resourceManager.CoinStoreItems.ContainsKey(clientItemDefinition.Id))
            player.SentCoinStoreItemDefinitionIds.TryAdd(clientItemDefinition.Id);
    }

    // The stores gather their tintable bundles' items when they load; walking every bundle here was a full scan for each
    // id a client named.
    private static bool HasTintChoice(IResourceManager resourceManager, ClientItemDefinition clientItemDefinition) =>
        resourceManager.Stores.IsInTintableBundle(clientItemDefinition.Id);
}
