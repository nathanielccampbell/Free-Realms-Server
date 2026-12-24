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
using Sanctuary.Packet.Common;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class InventoryPacketEquipByItemRecordHandler
{
    private static ILogger _logger = null!;
    private static IResourceManager _resourceManager = null!;
    private static IDbContextFactory<DatabaseContext> _dbContextFactory = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(InventoryPacketEquipByItemRecordHandler));

        _resourceManager = serviceProvider.GetRequiredService<IResourceManager>();
        _dbContextFactory = serviceProvider.GetRequiredService<IDbContextFactory<DatabaseContext>>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!InventoryEquipByItemRecord.TryRead(data, out var inventoryPacketEquipByItemRecord))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(InventoryEquipByItemRecord));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(InventoryEquipByItemRecord), inventoryPacketEquipByItemRecord);

        // Each equip queues a database write. While too many are waiting, refuse the packet before anything changes,
        // so a client can't queue them faster than the database saves them.
        if (!connection.CanQueueWork)
        {
            _logger.LogWarning("{connection} sent equips faster than the database saves them; refused one.", connection);

            connection.ReportFault();
            return true;
        }

        var clientItem = connection.Player.Items.SingleOrDefault(x => x.Definition == inventoryPacketEquipByItemRecord.ItemDefinitionId && x.Tint == inventoryPacketEquipByItemRecord.TintId);

        if (clientItem is null)
        {
            _logger.LogWarning("User tried to equip unknown item. {definition} {tint}", inventoryPacketEquipByItemRecord.ItemDefinitionId, inventoryPacketEquipByItemRecord.TintId);
            return true;
        }

        if (!_resourceManager.ClientItemDefinitions.TryGetValue(clientItem.Definition, out var clientItemDefinition))
        {
            _logger.LogWarning("User tried to equip unknown item definition. {id} {definition}", clientItem.Id, clientItem.Definition);
            return true;
        }

        // TODO: Handle other types.
        if (clientItemDefinition.Type != 1)
            return true;

        if (!_resourceManager.ItemClasses.TryGetValue(clientItemDefinition.Class, out var itemClass))
        {
            _logger.LogWarning("User tried to equip item with unknown class. {id} {definition} {class}",
                clientItem.Id, clientItem.Definition, clientItemDefinition.Class);
            return true;
        }

        var profile = connection.Player.Profiles.SingleOrDefault(x => x.Id == inventoryPacketEquipByItemRecord.JobId);

        if (profile is null)
        {
            _logger.LogWarning("Invalid player profile. {id} {profile}", clientItem.Id, inventoryPacketEquipByItemRecord.JobId);
            return true;
        }

        int? oldItemId = null;

        if (!profile.Items.TryGetValue(clientItemDefinition.Slot, out var profileItem))
        {
            profileItem = new ProfileItem();

            profileItem.Id = clientItem.Id;
            profileItem.Slot = clientItemDefinition.Slot;

            profile.Items.Add(profileItem.Slot, profileItem);
        }
        else
        {
            oldItemId = profileItem.Id;

            profileItem.Id = clientItem.Id;
            profileItem.Slot = clientItemDefinition.Slot;
        }

        var characterId = GuidHelper.GetPlayerId(connection.Player.Guid);
        var profileId = inventoryPacketEquipByItemRecord.JobId;
        var itemId = clientItem.Id;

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

            var dbItem = dbContext.Items
                .SingleOrDefault(x => x.CharacterId == characterId && x.Id == itemId);

            if (dbItem is null)
            {
                _logger.LogWarning("Invalid database item.");
                return;
            }

            if (oldItemId is not null)
            {
                var dbItemOld = dbProfile.Items.SingleOrDefault(x => x.Id == oldItemId);

                if (dbItemOld is not null)
                    dbProfile.Items.Remove(dbItemOld);
            }

            dbProfile.Items.Add(dbItem);

            if (dbContext.SaveChanges() <= 0)
            {
                _logger.LogWarning("Failed to save to database.");
                return;
            }
        });

        var clientUpdatePacketEquipItem = new ClientUpdatePacketEquipItem();

        clientUpdatePacketEquipItem.Guid = clientItem.Id;

        clientUpdatePacketEquipItem.Attachment.ModelName = clientItemDefinition.ModelName;
        clientUpdatePacketEquipItem.Attachment.TextureAlias = clientItemDefinition.TextureAlias;
        clientUpdatePacketEquipItem.Attachment.TintAlias = clientItemDefinition.TintAlias;
        clientUpdatePacketEquipItem.Attachment.TintId = clientItem.Tint == 0 ? clientItemDefinition.Icon.TintId : clientItem.Tint;
        clientUpdatePacketEquipItem.Attachment.CompositeEffectId = clientItemDefinition.CompositeEffectId;
        clientUpdatePacketEquipItem.Attachment.Slot = inventoryPacketEquipByItemRecord.EquipmentSlotId;

        clientUpdatePacketEquipItem.ProfileId = inventoryPacketEquipByItemRecord.JobId;

        clientUpdatePacketEquipItem.Equip = true;

        connection.SendTunneled(clientUpdatePacketEquipItem);

        var playerUpdatePacketEquipItemChange = new PlayerUpdatePacketEquipItemChange();

        playerUpdatePacketEquipItemChange.Guid = connection.Player.Guid;

        playerUpdatePacketEquipItemChange.Id = clientItem.Id;

        playerUpdatePacketEquipItemChange.Attachment = clientUpdatePacketEquipItem.Attachment;

        playerUpdatePacketEquipItemChange.ProfileId = connection.Player.ActiveProfileId;

        playerUpdatePacketEquipItemChange.ItemClassId = clientItemDefinition.Class;
        playerUpdatePacketEquipItemChange.WieldType = connection.Player.GetWieldType();

        if (inventoryPacketEquipByItemRecord.JobId == connection.Player.ActiveProfileId)
            connection.Player.SendTunneledToVisible(playerUpdatePacketEquipItemChange);

        connection.Player.SendToolbar();

        connection.Player.RefreshWeaponFlair(inventoryPacketEquipByItemRecord.JobId, inventoryPacketEquipByItemRecord.EquipmentSlotId);

        return true;
    }
}
