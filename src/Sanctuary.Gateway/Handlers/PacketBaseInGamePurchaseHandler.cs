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
public static class PacketBaseInGamePurchaseHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PacketBaseInGamePurchaseHandler));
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
            PacketInGamePurchasePreviewOrder.OpCode => PacketInGamePurchasePreviewOrderHandler.HandlePacket(connection, reader.Span),
            PacketInGamePurchasePlaceOrderPacket.OpCode => PacketInGamePurchasePlaceOrderPacketHandler.HandlePacket(connection, reader.Span),
            PacketInGamePurchaseWalletInfoRequest.OpCode => PacketInGamePurchaseWalletInfoRequestHandler.HandlePacket(connection),
            InGamePurchaseCurrencyCodesRequest.PacketNumber => PacketInGamePurchaseCurrencyCodesRequestHandler.HandlePacket(connection, reader.Span),
            PacketInGamePurchaseStateCodesRequest.OpCode => PacketInGamePurchaseStateCodesRequestHandler.HandlePacket(connection),
            InGamePurchaseCountryCodesRequest.PacketNumber => PacketInGamePurchaseCountryCodesRequestHandler.HandlePacket(connection, reader.Span),
            InGamePurchaseSubscriptionProductsRequest.PacketNumber => PacketInGamePurchaseSubscriptionProductsRequestHandler.HandlePacket(connection, reader.Span),
            InGamePurchaseAccountInfoRequest.PacketNumber => PacketInGamePurchaseAccountInfoRequestHandler.HandlePacket(connection, reader.Span),
            PacketInGamePurchaseStoreBundleContentRequest.OpCode => PacketInGamePurchaseStoreBundleContentRequestHandler.HandlePacket(connection, reader.Span),
            InGamePurchaseUpdateItemRequirementsRequest.OpCode => InGamePurchaseUpdateItemRequirementsRequestHandler.HandlePacket(connection),
            _ => false
        };
    }
}