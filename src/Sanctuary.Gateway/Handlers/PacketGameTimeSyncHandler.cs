using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class PacketGameTimeSyncHandler
{
    private static ILogger _logger = null!;

    private const int ServerRate = 8;
    private const long GameTimeEpoch = 1221361670;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PacketGameTimeSyncHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, Span<byte> data)
    {
        if (!GameTimeSync.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(GameTimeSync));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(GameTimeSync), packet);

        connection.SendTunneled(new PacketGameTimeSync
        {
            Time = ServerRate * (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - GameTimeEpoch),
            ServerRate = ServerRate,
            UseClientTime = false
        });

        return true;
    }
}