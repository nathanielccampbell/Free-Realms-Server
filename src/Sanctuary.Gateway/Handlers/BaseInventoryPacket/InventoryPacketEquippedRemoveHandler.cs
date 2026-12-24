using System;
using System.Linq;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Core.Helpers;
using Sanctuary.Database;
using Sanctuary.Game;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class InventoryPacketEquippedRemoveHandler
{
    private static ILogger _logger = null!;
    private static IResourceManager _resourceManager = null!;
    private static IDbContextFactory<DatabaseContext> _dbContextFactory = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(InventoryPacketEquippedRemoveHandler));

        _resourceManager = serviceProvider.GetRequiredService<IResourceManager>();
        _dbContextFactory = serviceProvider.GetRequiredService<IDbContextFactory<DatabaseContext>>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!InventoryEquippedRemove.TryRead(data, out var inventoryPacketEquippedRemove))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(InventoryEquippedRemove));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(InventoryEquippedRemove), inventoryPacketEquippedRemove);

        // Each unequip queues a database write. While too many are waiting, refuse the packet before anything changes,
        // so a client can't queue them faster than the database saves them.
        if (!connection.CanQueueWork)
        {
            _logger.LogWarning("{connection} sent unequips faster than the database saves them; refused one.", connection);

            connection.ReportFault();
            return true;
        }

        var profile = connection.Player.Profiles.SingleOrDefault(x => x.Id == inventoryPacketEquippedRemove.JobId);

        if (profile is null)
        {
            _logger.LogWarning("Invalid player profile id. {id}", inventoryPacketEquippedRemove.JobId);
            return true;
        }

        if (!profile.Items.TryGetValue(inventoryPacketEquippedRemove.EquipmentSlotId, out var profileItem))
        {
            _logger.LogWarning("User tried to unequip empty slot. {slot}", inventoryPacketEquippedRemove.EquipmentSlotId);
            return true;
        }

        var clientItem = connection.Player.Items.SingleOrDefault(x => x.Id == profileItem.Id);

        if (clientItem is null)
        {
            _logger.LogWarning("User tried to unequip unknown item. {id}", profileItem.Id);
            return true;
        }

        if (!_resourceManager.ClientItemDefinitions.TryGetValue(clientItem.Definition, out var clientItemDefinition))
        {
            _logger.LogWarning("User tried to equip unknown item definition. {id} {definition}", profileItem.Id, clientItem.Definition);
            return true;
        }

        if (!_resourceManager.ItemClasses.TryGetValue(clientItemDefinition.Class, out _))
        {
            _logger.LogWarning("User tried to equip unknown item class. {id} {definition}", profileItem.Id, clientItemDefinition.Class);
            return true;
        }

        profile.Items.Remove(inventoryPacketEquippedRemove.EquipmentSlotId);

        var characterId = GuidHelper.GetPlayerId(connection.Player.Guid);
        var profileId = inventoryPacketEquippedRemove.JobId;
        var itemId = profileItem.Id;

        connection.QueueWork(() =>
        {
            using var dbContext = _dbContextFactory.CreateDbContext();

            var dbProfile = dbContext.Profiles
                .Include(x => x.Items)
                .SingleOrDefault(x => x.CharacterId == characterId && x.Id == profileId);

            if (dbProfile is null)
            {
                _logger.LogWarning("Invalid database profile.");
                return;
            }

            var dbItem = dbProfile.Items.SingleOrDefault(x => x.Id == itemId);

            if (dbItem is null)
            {
                _logger.LogWarning("Invalid database item.");
                return;
            }

            dbProfile.Items.Remove(dbItem);

            if (dbContext.SaveChanges() <= 0)
            {
                _logger.LogWarning("Failed to save to database.");
                return;
            }
        });

        var clientUpdatePacketUnequipSlot = new ClientUpdatePacketUnequipSlot();

        clientUpdatePacketUnequipSlot.Slot = inventoryPacketEquippedRemove.EquipmentSlotId;
        clientUpdatePacketUnequipSlot.ProfileId = inventoryPacketEquippedRemove.JobId;

        connection.SendTunneled(clientUpdatePacketUnequipSlot);

        var playerUpdatePacketEquipItemChange = new PlayerUpdatePacketEquipItemChange();

        playerUpdatePacketEquipItemChange.Guid = connection.Player.Guid;

        playerUpdatePacketEquipItemChange.Id = clientItem.Id;

        playerUpdatePacketEquipItemChange.Attachment.Slot = inventoryPacketEquippedRemove.EquipmentSlotId;

        playerUpdatePacketEquipItemChange.ProfileId = inventoryPacketEquippedRemove.JobId;

        playerUpdatePacketEquipItemChange.WieldType = connection.Player.GetWieldType();

        if (inventoryPacketEquippedRemove.JobId == connection.Player.ActiveProfileId)
            connection.Player.SendTunneledToVisible(playerUpdatePacketEquipItemChange);

        connection.Player.SendToolbar();

        connection.Player.RefreshWeaponFlair(inventoryPacketEquippedRemove.JobId, inventoryPacketEquippedRemove.EquipmentSlotId);

        return true;
    }
}