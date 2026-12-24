using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Game.Zones;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class ClientHousingPacketRequestNameHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(ClientHousingPacketRequestNameHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!HousingRequestName.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(HousingRequestName));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(HousingRequestName), packet);

        if (connection.Player.Zone is HousingZone zone)
            zone.Runtime.Rename(connection.Player, packet.Name);

        return true;
    }
}
