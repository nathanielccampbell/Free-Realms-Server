using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Core.IO;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;
using Sanctuary.Core.Helpers;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class BaseActivityPacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(BaseActivityPacketHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, PacketReader reader, int serverType)
    {
        if (!reader.TryRead(out byte opCode))
        {
            _logger.LogError("Failed to read opcode from packet. ( Data: {data} )", PacketLog.Hex(reader.Span));
            return false;
        }

        return opCode switch
        {
            ActivityJoinRequest.PacketNumber => ActivityPacketJoinActivityRequestHandler.HandlePacket(connection, reader.Span, serverType),
            ActivityListRefreshRequest.PacketNumber => ActivityPacketActivityListRefreshRequestHandler.HandlePacket(connection, reader.Span, serverType),
            _ => false
        };
    }
}