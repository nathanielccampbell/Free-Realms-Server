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
public static class BaseHousingPacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(BaseHousingPacketHandler));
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
            HousingPlaceFixtureRequest.PacketNumber => ClientHousingPacketPlaceFixtureRequestHandler.HandlePacket(connection, reader.Span),
            ClientHousingPacketPlaceFixture.OpCode => ClientHousingPacketPlaceFixtureHandler.HandlePacket(connection, reader.Span),
            HousingPickupFixture.PacketNumber => ClientHousingPacketPickupFixtureHandler.HandlePacket(connection, reader.Span),
            ClientHousingPacketPickupAllFixturesHandler.OpCode => ClientHousingPacketPickupAllFixturesHandler.HandlePacket(connection, reader.Span),
            ClientHousingPacketSaveFixture.OpCode => ClientHousingPacketSaveFixtureHandler.HandlePacket(connection, reader.Span),
            HousingSetEditMode.PacketNumber => ClientHousingPacketSetEditModeHandler.HandlePacket(connection, reader.Span),
            HousingLeaveHouse.PacketNumber => ClientHousingPacketLeaveHouseHandler.HandlePacket(connection, reader.Span),
            HousingToggleLocked.PacketNumber => ClientHousingPacketToggleLockedHandler.HandlePacket(connection, reader.Span),
            HousingToggleFloraAllowed.PacketNumber => ClientHousingPacketToggleFloraAllowedHandler.HandlePacket(connection, reader.Span),
            HousingTogglePetAutospawn.PacketNumber => ClientHousingPacketTogglePetAutospawnHandler.HandlePacket(connection, reader.Span),
            HousingRequestPlayerHouses.PacketNumber => ClientHousingPacketRequestPlayerHousesHandler.HandlePacket(connection, reader.Span),
            HousingInvitePlayer.PacketNumber => ClientHousingPacketInvitePlayerHandler.HandlePacket(connection, reader.Span),
            HousingDeclineInvite.PacketNumber => ClientHousingPacketDeclineInviteHandler.HandlePacket(connection, reader.Span),
            HousingRequestName.PacketNumber => ClientHousingPacketRequestNameHandler.HandlePacket(connection, reader.Span),
            HousingEnterRequest.PacketNumber => ClientHousingPacketEnterRequestHandler.HandlePacket(connection, reader.Span),
            ClientHousingPacketRequestGrantHandler.OpCode => ClientHousingPacketRequestGrantHandler.HandlePacket(connection, reader.Span),
            HousingApplyCustomizationToFixtureGroupAndType.PacketNumber => ClientHousingPacketApplyCustomizationToFixtureGroupAndTypeHandler.HandlePacket(connection, reader.Span),
            HousingRemoveCustomizationFromFixtureGroupAndType.PacketNumber => ClientHousingPacketRemoveCustomizationFromFixtureGroupAndTypeHandler.HandlePacket(connection, reader.Span),
            _ => false
        };
    }
}
