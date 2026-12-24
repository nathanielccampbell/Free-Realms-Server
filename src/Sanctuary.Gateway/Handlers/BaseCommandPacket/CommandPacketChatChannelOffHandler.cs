using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;
using Sanctuary.Packet.Common.Chat;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class CommandPacketChatChannelOffHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(CommandPacketChatChannelOffHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!CommandChatChannelOff.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(CommandChatChannelOff));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(CommandChatChannelOff), packet);

        if (Enum.TryParse<ChatChannel>(packet.ChannelName, out var chatChannel))
            connection.Player.ChatChannelStatus.AddOrUpdate(chatChannel, false, (_, _) => false);

        return true;
    }
}