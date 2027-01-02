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
public static class PetBasePacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PetBasePacketHandler));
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
            PetEquip.PacketNumber => PetEquipPacketHandler.HandlePacket(connection, reader.Span),
            PetRequestName.PacketNumber => PetRequestNamePacketHandler.HandlePacket(connection, reader.Span),
            PetTrickFavoriteSet.PacketNumber => PetTrickFavoriteSetPacketHandler.HandlePacket(connection, reader.Span),
            PetUtility.PacketNumber => PetUtilityPacketHandler.HandlePacket(connection, reader.Span),
            PetUtilityFeed.PacketNumber => PetUtilityFeedPacketHandler.HandlePacket(connection, reader.Span),
            PetUtilityGroom.PacketNumber => PetUtilityGroomPacketHandler.HandlePacket(connection, reader.Span),
            PetTactileNotify.PacketNumber => PetTactileNotifyHandler.HandlePacket(connection, reader.Span),
            PetPerformTrick.PacketNumber => PetPerformTrickPacketHandler.HandlePacket(connection, reader.Span),
            PetTrickGestureResult.PacketNumber => PetTrickGestureResultHandler.HandlePacket(connection, reader.Span),
            PetInWater.PacketNumber => PetInWaterPacketHandler.HandlePacket(connection, reader.Span),
            PetUiMode.PacketNumber => PetUiModePacketHandler.HandlePacket(connection, reader.Span),
            PetSummonRecall.PacketNumber => PetSummonRecallPacketHandler.HandlePacket(connection, reader.Span),
            _ => false
        };
    }
}
