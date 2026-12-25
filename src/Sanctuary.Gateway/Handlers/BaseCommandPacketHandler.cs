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
public static class BaseCommandPacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(BaseCommandPacketHandler));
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
            CommandFreeInteractionNpc.PacketNumber => FreeInteractionNpcHandler.HandlePacket(connection, reader.Span),
            CommandInteractRequest.PacketNumber => CommandPacketInteractRequestHandler.HandlePacket(connection, reader.Span),
            CommandDialogResponse.PacketNumber => PacketDialogResponseHandler.HandlePacket(connection, reader.Span),
            CommandInteractionStartWheel.PacketNumber => CommandPacketInteractionStartWheelHandler.HandlePacket(connection, reader.Span),
            CommandEndDialog.PacketNumber => CommandPacketEndDialogHandler.HandlePacket(connection, reader.Span),
            CommandInteractionSelect.PacketNumber => CommandPacketInteractionSelectHandler.HandlePacket(connection, reader.Span),
            CommandSetProfile.PacketNumber => CommandPacketSetProfileHandler.HandlePacket(connection, reader.Span),
            CommandAddFriendRequest.PacketNumber => CommandPacketAddFriendRequestHandler.HandlePacket(connection, reader.Span),
            CommandRemoveFriendRequest.PacketNumber => CommandPacketRemoveFriendRequestHandler.HandlePacket(connection, reader.Span),
            CommandConfirmFriendResponse.PacketNumber => CommandPacketConfirmFriendResponseHandler.HandlePacket(connection, reader.Span),
            CommandPacketSetChatBubbleColor.OpCode => CommandPacketSetChatBubbleColorHandler.HandlePacket(connection, reader.Span),
            CommandSelectPlayer.PacketNumber => CommandPacketSelectPlayerHandler.HandlePacket(connection, reader.Span),
            CommandFriendsPositionRequest.PacketNumber => CommandPacketFriendsPositionRequestHandler.HandlePacket(connection),
            CommandIgnoreRequest.PacketNumber => CommandPacketIgnoreRequestHandler.HandlePacket(connection, reader.Span),
            CommandChatChannelOn.PacketNumber => CommandPacketChatChannelOnHandler.HandlePacket(connection, reader.Span),
            CommandChatChannelOff.PacketNumber => CommandPacketChatChannelOffHandler.HandlePacket(connection, reader.Span),
            CommandQuestAbandon.PacketNumber => CommandPacketQuestAbandonHandler.HandlePacket(connection, reader.Span),
            _ => false
        };
    }
}