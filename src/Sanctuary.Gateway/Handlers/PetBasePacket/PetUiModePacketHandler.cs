using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class PetUiModePacketHandler
{
    private static ILogger _logger = null!;

    private const int PetUiModeInactive = 0;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PetUiModePacketHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!PetUiMode.TryRead(data, out var petUiModePacket))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(PetUiMode));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(PetUiMode), petUiModePacket);

        connection.Player.PlayerPet.QueueAction(() => connection.Player.PlayerPet.SetPetUiMode(petUiModePacket.Mode != PetUiModeInactive));

        return true;
    }
}
