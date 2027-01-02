using System;
using System.Linq;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Game;
using Sanctuary.Game.Helpers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class QuickChatSendTellPacketHandler
{
    private static ILogger _logger = null!;
    private static IZoneManager _zoneManager = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(QuickChatSendTellPacketHandler));

        _zoneManager = serviceProvider.GetRequiredService<IZoneManager>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!QuickChatSendTell.TryRead(data, out var request))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(QuickChatSendTell));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(QuickChatSendTell), request);

        if (connection.Player.IsMuted() || !ChatLimits.TryUseAllowance(connection.Player))
            return true;

        if (string.IsNullOrEmpty(request.ToName))
            return true;

        if (!_zoneManager.TryGetPlayer(request.ToName, out var toPlayer))
            return true;

        if (toPlayer.Ignores.Any(x => x.Guid == connection.Player.Guid))
            return true;

        toPlayer.SendTunneled(new QuickChatSendTellPacket
        {
            Id = request.PhraseId,
            Guid = request.FromEntityId,
            Name = connection.Player.Name,
            Unknown = request.Unknown1,
            ToName = request.ToName
        });

        return true;
    }
}
