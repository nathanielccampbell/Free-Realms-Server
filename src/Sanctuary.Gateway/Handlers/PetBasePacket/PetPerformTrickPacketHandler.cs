using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class PetPerformTrickPacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PetPerformTrickPacketHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!PetPerformTrick.TryRead(data, out var petPerformTrickPacket))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(PetPerformTrick));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(PetPerformTrick), petPerformTrickPacket);

        connection.Player.PlayerPet.QueueAction(() => connection.Player.PlayerPet.PerformPetTrick(petPerformTrickPacket.TrickId));

        return true;
    }
}
