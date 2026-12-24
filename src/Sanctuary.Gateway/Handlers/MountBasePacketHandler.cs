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
public static class MountBasePacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(MountBasePacketHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, PacketReader reader)
    {
        if (!reader.TryRead(out byte opCode))
        {
            _logger.LogError("Failed to read opcode from packet. ( Data: {data} )", PacketLog.Hex(reader.Span));
            return false;
        }

        return opCode switch
        {
            MountRequest.PacketNumber => PacketMountRequestHandler.HandlePacket(connection, reader.Span),
            MountDismountRequest.PacketNumber => PacketDismountRequestHandler.HandlePacket(connection),
            MountSpawn.PacketNumber => PacketMountSpawnHandler.HandlePacket(connection, reader.Span),
            MountSpawnByItemDefinitionId.PacketNumber => PacketMountSpawnByItemDefinitionIdHandler.HandlePacket(connection, reader.Span),
            _ => false
        };
    }
}