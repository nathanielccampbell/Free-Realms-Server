using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class CoinStoreItemDefinitionsRequestPacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(CoinStoreItemDefinitionsRequestPacketHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!CoinStoreItemDefinitionsRequest.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(CoinStoreItemDefinitionsRequest));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(CoinStoreItemDefinitionsRequest), packet);

        var coinStoreItemDefinitionsResponsePacket = new CoinStoreItemDefinitionsResponsePacket();

        coinStoreItemDefinitionsResponsePacket.Success = true;

        coinStoreItemDefinitionsResponsePacket.ItemDefinitions = [.. packet.ItemDefinitionIds];

        connection.SendTunneled(coinStoreItemDefinitionsResponsePacket);

        return true;
    }
}