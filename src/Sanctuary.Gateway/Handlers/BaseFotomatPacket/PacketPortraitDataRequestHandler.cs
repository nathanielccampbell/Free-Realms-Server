using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Core.Helpers;
using Sanctuary.Game;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class PacketPortraitDataRequestHandler
{
    private static ILogger _logger = null!;
    private static IZoneManager _zoneManager = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PacketPortraitDataRequestHandler));
        _zoneManager = serviceProvider.GetRequiredService<IZoneManager>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!PortraitImageRequest.TryRead(data, out var packetPortraitDataRequest))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(PortraitImageRequest));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(PortraitImageRequest), packetPortraitDataRequest);

        if (!Enum.TryParse<PortraitProvider>(packetPortraitDataRequest.PictureKind, out var portraitProvider)
            || !Enum.IsDefined(portraitProvider))
            return true;

        if (!_zoneManager.TryGetPlayer(packetPortraitDataRequest.EntityId, out var portraitPlayer))
            return true;

        var packetPlayerImageData = portraitPlayer.GetPortraitPacket(portraitProvider);

        if (packetPlayerImageData is null)
            return true;

        connection.SendTunneled(packetPlayerImageData);

        return true;
    }
}
