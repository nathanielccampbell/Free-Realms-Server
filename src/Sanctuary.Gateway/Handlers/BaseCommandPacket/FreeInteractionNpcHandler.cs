using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class FreeInteractionNpcHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(FreeInteractionNpcHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!CommandFreeInteractionNpc.TryRead(data, out var freeInteractionNpc))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(CommandFreeInteractionNpc));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(CommandFreeInteractionNpc), freeInteractionNpc);
        return true;
    }
}
