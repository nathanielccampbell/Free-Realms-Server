using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Game.Zones;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class ClientHousingPacketSaveFixtureHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(ClientHousingPacketSaveFixtureHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!HousingSaveFixture.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(HousingSaveFixture));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(HousingSaveFixture), packet);

        if (connection.Player.Zone is HousingZone zone)
        {
            zone.Runtime.SaveFixture(
                connection.Player,
                packet.FixtureId,
                packet.Position,
                packet.Rotation,
                packet.Scale,
                new CustomizationDetail
                {
                    Type = packet.Customization.CustomizationType,
                    TextureAlias = packet.Customization.TextureAlias,
                    TintAlias = packet.Customization.TintAlias,
                    TintId = packet.Customization.TintId,
                    TextureOverride = packet.Customization.ReplacementTextureAlias
                });
        }

        return true;
    }
}
