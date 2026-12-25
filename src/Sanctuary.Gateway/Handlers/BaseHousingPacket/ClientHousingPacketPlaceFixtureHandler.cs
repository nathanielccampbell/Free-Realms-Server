using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Game.Zones;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class ClientHousingPacketPlaceFixtureHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(ClientHousingPacketPlaceFixtureHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!HousingPlaceFixture.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(HousingPlaceFixture));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(HousingPlaceFixture), packet);

        if (connection.Player.Zone is HousingZone zone)
        {
            zone.Runtime.PlaceFixture(
                connection.Player,
                packet.ItemDefinitionId,
                packet.Position,
                packet.Rotation,
                packet.Scale);
        }

        return true;
    }
}
