using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class MiniGameStartGamePacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(MiniGameStartGamePacketHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!MiniGameStartGame.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(MiniGameStartGame));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(MiniGameStartGame), packet);

        if (DailyWheelHandler.TryStart(connection, packet.StateId))
            return true;

        if (FlashMinigameHandler.TryStart(connection, packet.StateId))
            return true;

        // The packets the server sends name these two the other way round. Sent back in the order they came.
        if (FishingHandler.TryStart(connection, packet.StateId, packet.GameId, packet.GroupId))
            return true;

        connection.SendTunneled(new MiniGameGameStartPacket(packet.StateId, packet.GameId, packet.GroupId));

        return true;
    }
}