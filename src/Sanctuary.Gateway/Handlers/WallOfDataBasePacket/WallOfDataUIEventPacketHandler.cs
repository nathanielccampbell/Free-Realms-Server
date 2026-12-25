using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Game;
using Sanctuary.Game.Quests;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class WallOfDataUIEventPacketHandler
{
    private static ILogger _logger = null!;
    private static IResourceManager _resourceManager = null!;
    private static IQuestManager _questManager = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(WallOfDataUIEventPacketHandler));

        _resourceManager = serviceProvider.GetRequiredService<IResourceManager>();
        _questManager = serviceProvider.GetRequiredService<IQuestManager>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!UiLogEvent.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(UiLogEvent));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(UiLogEvent), packet);

        // Opening "My Houses" only reports a UI event, so refresh the house list when the player opens it.
        if (packet.InterfacePartName == "MyStuffBrowser" && packet.FunctionName == "GotoMyHouses")
            ClientHousingPacketRequestPlayerHousesHandler.SendHouseList(connection);
        if (packet.InterfacePartName == "StoryBook" && packet.FunctionName == "AbandonQuest" && int.TryParse(packet.Argument, out var questId))
            _questManager.AbandonQuest(connection.Player, questId);

        return true;
    }
}