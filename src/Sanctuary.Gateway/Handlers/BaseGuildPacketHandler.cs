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
public static class BaseGuildPacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(BaseGuildPacketHandler));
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
            GuildCreate.PacketNumber => GuildCreatePacketHandler.HandlePacket(connection, reader.Span),
            GuildInvite.PacketNumber => GuildInvitePacketHandler.HandlePacket(connection, reader.Span),
            GuildPromote.PacketNumber => GuildPromotePacketHandler.HandlePacket(connection, reader.Span),
            GuildDemote.PacketNumber => GuildDemotePacketHandler.HandlePacket(connection, reader.Span),
            GuildRemove.PacketNumber => GuildRemovePacketHandler.HandlePacket(connection, reader.Span),
            GuildQuit.PacketNumber => GuildQuitPacketHandler.HandlePacket(connection, reader.Span),
            GuildInviteAccept.PacketNumber => GuildInviteAcceptPacketHandler.HandlePacket(connection, reader.Span),
            GuildInviteDecline.PacketNumber => GuildInviteDeclinePacketHandler.HandlePacket(connection, reader.Span),
            GuildInviteTimeOut.PacketNumber => GuildInviteTimeOutPacketHandler.HandlePacket(connection, reader.Span),
            GuildNameRequest.PacketNumber => GuildNameRequestPacketHandler.HandlePacket(connection, reader.Span),
            GuildMemberLocationRequest.OpCode => GuildMemberLocationRequestHandler.HandlePacket(connection),
            GuildRenameGuild.PacketNumber => GuildRenameGuildPacketHandler.HandlePacket(connection, reader.Span),
            GuildPaidRenameCheckRequest.PacketNumber => GuildPaidRenameCheckRequestPacketHandler.HandlePacket(connection, reader.Span),
            _ => false
        };
    }
}