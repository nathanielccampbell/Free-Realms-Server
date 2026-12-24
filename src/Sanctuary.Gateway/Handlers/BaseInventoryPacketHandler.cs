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
public static class BaseInventoryPacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(BaseInventoryPacketHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, PacketReader reader)
    {
        if (!reader.TryRead(out short opCode))
        {
            _logger.LogError("Failed to read opcode from packet. ( Data: {data} )", PacketLog.Hex(reader.Span));
            return false;
        }

        return opCode switch
        {
            InventoryEquippedRemove.PacketNumber => InventoryPacketEquippedRemoveHandler.HandlePacket(connection, reader.Span),
            InventoryEquipByGuid.PacketNumber => InventoryPacketEquipByGuidHandler.HandlePacket(connection, reader.Span),
            InventoryItemActionBarAssign.PacketNumber => InventoryPacketItemActionBarAssignHandler.HandlePacket(connection, reader.Span),
            InventoryEquipByItemRecord.PacketNumber => InventoryPacketEquipByItemRecordHandler.HandlePacket(connection, reader.Span),
            InventoryUseStyleCard.PacketNumber => InventoryPacketUseStyleCardHandler.HandlePacket(connection, reader.Span),
            InventoryPreviewStyleCard.PacketNumber => InventoryPacketPreviewStyleCardHandler.HandlePacket(connection, reader.Span),
            InventoryUseStyleCardByItemRecord.PacketNumber => InventoryPacketUseStyleCardByItemRecordHandler.HandlePacket(connection, reader.Span),
            _ => false
        };
    }
}