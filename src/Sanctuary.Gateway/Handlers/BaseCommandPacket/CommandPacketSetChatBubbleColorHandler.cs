using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class CommandPacketSetChatBubbleColorHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(CommandPacketSetChatBubbleColorHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!CommandSetChatBubbleColor.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(CommandSetChatBubbleColor));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(CommandSetChatBubbleColor), packet);

        connection.Player.ChatBubbleForegroundColor = packet.ForegroundColor;
        connection.Player.ChatBubbleBackgroundColor = packet.BackgroundColor;
        connection.Player.ChatBubbleSize = packet.Size;

        connection.Player.SendTunneledToVisible(new CommandPacketSetChatBubbleColor
        {
            ChatBubbleForegroundColor = packet.ForegroundColor,
            ChatBubbleBackgroundColor = packet.BackgroundColor,
            ChatBubbleSize = packet.Size,
            Guid = connection.Player.Guid
        });

        return true;
    }
}