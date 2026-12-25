using System;
using System.Linq;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class PlayerTitleRequestSelectPacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PlayerTitleRequestSelectPacketHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!PlayerTitleRequestSelect.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(PlayerTitleRequestSelect));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(PlayerTitleRequestSelect), packet);

        var selectedTitle = connection.Player.Titles.FirstOrDefault(x => x.Id == packet.TitleId);

        connection.Player.ActiveTitle = selectedTitle is null ? 0 : selectedTitle.Id;

        // Send an update to all players

        var playerUpdatePacketPlayerTitle = new PlayerUpdatePacketPlayerTitle();

        playerUpdatePacketPlayerTitle.Guid = connection.Player.Guid;

        if (selectedTitle is not null)
            playerUpdatePacketPlayerTitle.Title = selectedTitle;

        connection.Player.SendTunneledToVisible(playerUpdatePacketPlayerTitle, true);

        return true;
    }
}