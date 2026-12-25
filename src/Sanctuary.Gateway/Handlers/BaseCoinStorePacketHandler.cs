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
public static class BaseCoinStorePacketHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(BaseCoinStorePacketHandler));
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
            CoinStoreItemDefinitionsRequestPacket.OpCode => CoinStoreItemDefinitionsRequestPacketHandler.HandlePacket(connection, reader.Span),
            CoinStoreSellToClientRequest.PacketNumber => CoinStoreSellToClientRequestPacketHandler.HandlePacket(connection, reader.Span),
            CoinStoreBuyFromClientRequest.PacketNumber => CoinStoreBuyFromClientRequestPacketHandler.HandlePacket(connection, reader.Span),
            CoinStoreItemDynamicListUpdateRequest.PacketNumber => CoinStoreItemDynamicListUpdateRequestPacketHandler.HandlePacket(connection, reader.Span),
            _ => false
        };
    }
}