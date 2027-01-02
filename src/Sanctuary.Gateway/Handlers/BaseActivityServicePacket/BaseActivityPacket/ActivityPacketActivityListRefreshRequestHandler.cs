using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class ActivityPacketActivityListRefreshRequestHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(ActivityPacketActivityListRefreshRequestHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data, int serverType)
    {
        if (!ActivityListRefreshRequest.TryRead(data, out _))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(ActivityListRefreshRequest));
            return false;
        }

        _logger.LogTrace("Received {name} packet.", nameof(ActivityListRefreshRequest));

        // TODO

        return true;
    }
}