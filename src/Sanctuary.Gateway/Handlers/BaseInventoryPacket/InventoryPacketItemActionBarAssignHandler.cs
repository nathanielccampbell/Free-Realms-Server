using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Game;
using Sanctuary.Game.Entities;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class InventoryPacketItemActionBarAssignHandler
{
    private static ILogger _logger = null!;
    private static IResourceManager _resourceManager = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(InventoryPacketItemActionBarAssignHandler));

        _resourceManager = serviceProvider.GetRequiredService<IResourceManager>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!InventoryItemActionBarAssign.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(InventoryItemActionBarAssign));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(InventoryItemActionBarAssign), packet);

        // A real client only names one of the bar's four slots. Any other slot number would add an entry the client never
        // shows, and, for an item on cooldown, a scheduled re-enable packet that every zone tick walks until it is sent.
        if (!Player.IsItemActionBarSlot(packet.ActionBarSlotId))
            return true;

        var clientUpdatePacketUpdateActionBarSlot = new ClientUpdatePacketUpdateActionBarSlot
        {
            Data =
            {
                Id = 2,
                Slot = packet.ActionBarSlotId
            }
        };

        if (!connection.Player.ActionBars.ContainsKey(2))
        {
            connection.Player.ActionBars[2] = new Packet.Common.ClientActionBar { Id = 2 };
        }

        // Cancel any previously scheduled slot packet for this action bar and slot since it's being reassigned
        connection.Player.CancelScheduledSlotPacket(2, packet.ActionBarSlotId);

        if (packet.ItemId == 0)
        {
            clientUpdatePacketUpdateActionBarSlot.Slot.IsEmpty = true;

            connection.Player.ActionBars[2].Slots.Remove(packet.ActionBarSlotId);

            if (connection.Player.ActionBarItemGuids.ContainsKey(2))
            {
                connection.Player.ActionBarItemGuids[2].Remove(packet.ActionBarSlotId);
            }

            connection.SendTunneled(clientUpdatePacketUpdateActionBarSlot);

            return true;
        }

        var clientItem = connection.Player.Items.SingleOrDefault(x => x.Id == packet.ItemId);

        if (clientItem is null)
        {
            _logger.LogWarning("User tried to equip unknown item. {guid}", packet.ItemId);
            return true;
        }

        if (!_resourceManager.ClientItemDefinitions.TryGetValue(clientItem.Definition, out var clientItemDefinition))
        {
            _logger.LogWarning("User tried to equip unknown item definition. {guid} {definition}", packet.ItemId, clientItem.Definition);
            return true;
        }

        // Color-variant items share one Icon.Id and differ only by TintId.
        var iconTintId = clientItem.Tint == 0 ? clientItemDefinition.Icon.TintId : clientItem.Tint;

        if (!connection.Player.ActionBarItemGuids.ContainsKey(2))
        {
            connection.Player.ActionBarItemGuids[2] = new Dictionary<int, int>();
        }
        connection.Player.ActionBarItemGuids[2][packet.ActionBarSlotId] = packet.ItemId;

        if (connection.Player.TryGetItemCooldown(clientItemDefinition.Id, out var totalCooldownMs, out var elapsedCooldownMs))
        {
            connection.Player.ActionBars[2].Slots[packet.ActionBarSlotId] = new Packet.Common.ActionBarSlot
            {
                IsEmpty = false,
                IconId = clientItemDefinition.Icon.Id,
                IconTintId = iconTintId,
                NameId = clientItemDefinition.NameId,
                Unknown5 = 1,
                Unknown6 = 4,
                Unknown7 = 15,
                Enabled = false,
                TotalRefreshTime = totalCooldownMs,
                Quantity = clientItem.Count,
                ForceDismount = true
            };

            connection.Player.StartActionBarCooldown(2, packet.ActionBarSlotId, clientItemDefinition.Icon.Id,
                clientItemDefinition.NameId, clientItem.Count, totalCooldownMs, iconTintId, elapsedCooldownMs);

            return true;
        }

        clientUpdatePacketUpdateActionBarSlot.Slot.IsEmpty = false;

        clientUpdatePacketUpdateActionBarSlot.Slot.IconId = clientItemDefinition.Icon.Id;
        clientUpdatePacketUpdateActionBarSlot.Slot.IconTintId = iconTintId;
        clientUpdatePacketUpdateActionBarSlot.Slot.NameId = clientItemDefinition.NameId;

        clientUpdatePacketUpdateActionBarSlot.Slot.Unknown5 = 1;
        clientUpdatePacketUpdateActionBarSlot.Slot.Unknown6 = 4;
        clientUpdatePacketUpdateActionBarSlot.Slot.Unknown7 = 15;

        clientUpdatePacketUpdateActionBarSlot.Slot.Enabled = true;

        clientUpdatePacketUpdateActionBarSlot.Slot.Unknown10 = 1000;
        clientUpdatePacketUpdateActionBarSlot.Slot.TotalRefreshTime = 1000;
        clientUpdatePacketUpdateActionBarSlot.Slot.Quantity = clientItem.Count;
        clientUpdatePacketUpdateActionBarSlot.Slot.ForceDismount = true;
        clientUpdatePacketUpdateActionBarSlot.Slot.Unknown15 = 1000;

        connection.Player.ActionBars[2].Slots[packet.ActionBarSlotId] = new Packet.Common.ActionBarSlot
        {
            IsEmpty = false,
            IconId = clientItemDefinition.Icon.Id,
            IconTintId = iconTintId,
            NameId = clientItemDefinition.NameId,
            Unknown5 = 1,
            Unknown6 = 4,
            Unknown7 = 15,
            Enabled = true,
            Unknown10 = 1000,
            TotalRefreshTime = 1000,
            Quantity = clientItem.Count,
            ForceDismount = true,
            Unknown15 = 1000
        };

        connection.SendTunneled(clientUpdatePacketUpdateActionBarSlot);

        return true;
    }
}