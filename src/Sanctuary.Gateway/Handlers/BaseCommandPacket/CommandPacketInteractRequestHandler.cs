using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Core.Helpers;
using Sanctuary.Core.IO;
using Sanctuary.Database;
using Sanctuary.Database.Entities;
using Sanctuary.Game;
using Sanctuary.Game.Collections;
using Sanctuary.Game.Entities;
using Sanctuary.Game.Jobs;
using Sanctuary.Game.Quests;
using Sanctuary.Game.Resources;
using Sanctuary.Game.Resources.Definitions;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;
using Sanctuary.Packet.Common.Attributes;
using Sanctuary.Game.Helpers;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class CommandPacketInteractRequestHandler
{
    private const int MinQuestPickupIntervalMs = 500;

    private static ILogger _logger = null!;
    private static IDbContextFactory<DatabaseContext> _dbContextFactory = null!;
    private static IResourceManager _resourceManager = null!;
    private static IRewardManager _rewardManager = null!;
    private static IQuestManager _questManager = null!;
    private static IJobManager _jobManager = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(CommandPacketInteractRequestHandler));
        _dbContextFactory = serviceProvider.GetRequiredService<IDbContextFactory<DatabaseContext>>();
        _resourceManager = serviceProvider.GetRequiredService<IResourceManager>();
        _rewardManager = serviceProvider.GetRequiredService<IRewardManager>();
        _questManager = serviceProvider.GetRequiredService<IQuestManager>();
        _jobManager = serviceProvider.GetRequiredService<IJobManager>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!CommandInteractRequest.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(CommandInteractRequest));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(CommandInteractRequest), packet);

        if (!connection.Player.Zone.TryGetEntity(packet.EntityId, out var entity))
            return true;

        if (entity is CollectionNode collectionNode)
            return HandleCollectionNode(connection, collectionNode);

        // Upstream OSFR: a pet's treasure chest pays its owner. (A chest item that is a collection entry ticks the
        // collection on the next login, not at once: Evergrove's collection updates are not wired to it yet.)
        if (entity is PetTreasureChest petTreasureChest)
        {
            if (PetHelper.TryOpenTreasureChest(connection.Player, petTreasureChest, _rewardManager, _resourceManager, _dbContextFactory,
                    _logger, out var itemDrop) && itemDrop is not null)
                _rewardManager.TryGrantReward(connection.Player, itemDrop, petTreasureChest.Guid);

            return true;
        }

        // Evergrove: a job trainer always shows a menu, even with a single job to teach, so taking a job is picked
        // and never done by the click alone. Quest NPCs go through upstream's own interaction (Npc.OnInteract).
        if (entity is Npc npc && JobTrainers.IsTrainer(npc.DefinitionId))
        {
            var trainerOptions = _jobManager.GetTrainerOptions(connection.Player, npc);

            if (trainerOptions.Count > 0)
            {
                if (!InteractionMenuHelper.CanInteract(npc, connection.Player))
                    return true;

                connection.Player.LastInteractNpcGuid = npc.Guid;
                connection.Player.LastInteractAt = DateTime.UtcNow;

                var options = connection.Player.Zone.GetInteractionOptions(connection.Player, npc).ToList();
                options.AddRange(trainerOptions);
                connection.Player.SendInteractionMenu(npc, options, npc.InteractionList?.Interactions ?? npc.Interactions);
                return true;
            }
        }

        entity.OnInteract(connection.Player);
        return true;
    }

    private static bool HandleCollectionNode(GatewayConnection connection, CollectionNode node)
    {
        // "Too far away" is written as "not within range", so a NaN position, which compares false with
        // everything, is out of range rather than in it. Out of range, the player is walked in (upstream OSFR).
        if (!Positions.IsWithinRange(connection.Player.Position, node.Position, node.InteractRange))
        {
            if (Positions.IsFinite(connection.Player.Position))
            {
                connection.SendTunneled(new CommandPacketMoveAndInteract
                {
                    Position = node.Position,
                    Guid = node.Guid
                });
            }

            return true;
        }

        if (node.SpawnDefinition.HasCollectionEntry)
            return HandleCollectionEntryNode(connection, node);

        // A quest pickup (homework, tools, firewood) is player-specific (upstream OSFR #166): each player sees and takes
        // their own while one of their quests needs it.
        if (node.PoolDefinition.PlayerSpecific)
            return HandlePlayerCollectionNode(connection, node);

        // A shared pickup with nothing to give exists only for a quest's Collect step: it can be taken only while a
        // quest needs it, or it disappears for 30 seconds for nothing. Drop tables live on pools since upstream OSFR
        // #151. (Every shipped quest pickup is player-specific now; this keeps a shared one from being emptied.)
        if (!node.PoolDefinition.HasDrop && !_questManager.NeedsCollectionNode(connection.Player, node.TypeDefinition.Key))
        {
            ChatHelper.SendSystemMessage(connection.Player, "You don't need this right now.");
            return true;
        }

        if (!node.TryReserve())
            return true;

        if (!node.PoolDefinition.HasDrop)
        {
            // A node that exists for a quest's Collect goal (homework, ore): nothing to give, so just gather it.
            node.CompleteCollection();
            _questManager.OnEvent(connection.Player, new NodeGatheredEvent(node));
            return true;
        }

        return HandleItemDropNode(connection, node);
    }

    /// <summary>
    /// A player-specific quest pickup (upstream OSFR #166): only while one of the player's quests can take it. Picking
    /// it up hides it for this player, ticks its quest collection entry when it has one, and credits the quest.
    /// </summary>
    private static bool HandlePlayerCollectionNode(GatewayConnection connection, CollectionNode node)
    {
        var player = connection.Player;

        if (!_questManager.CanGatherQuestNode(player, node))
        {
            ChatHelper.SendSystemMessage(player, "You don't need this right now.");
            return true;
        }

        // Evergrove: every pickup is saved to the database, and abandoning and retaking the quest brings the pickups
        // back, so a modified client could pick them up as fast as it sends. A pickup that comes too soon changes
        // nothing and leaves the node where it is; a person clicking stays well under two a second.
        var now = Environment.TickCount64;

        if (now < player.NextQuestPickupAt)
            return true;

        player.NextQuestPickupAt = now + MinQuestPickupIntervalMs;

        player.OnRemoveVisibleNpcGracefully(node, animate: true);

        // Upstream records the entry in its own collection table; Evergrove's live tables are
        // CharacterCollectionEntries and CharacterCompletedCollections, so the coins' path below records it.
        var entryId = node.TypeDefinition.CollectionEntryId;

        if (entryId != 0 && !player.CollectedCollectionEntries.Contains(entryId))
            TryRecordCollectionEntry(connection, node, entryId);

        _questManager.OnEvent(player, new NodeGatheredEvent(node));
        return true;
    }

    /// <summary>
    /// An exploration coin: ticks one entry of its collection for this character, once, and then disappears for
    /// this character only. Nothing is paid for the coin; finishing the collection pays its reward items and stars.
    /// </summary>
    private static bool HandleCollectionEntryNode(GatewayConnection connection, CollectionNode node)
    {
        var player = connection.Player;

        var result = TryRecordCollectionEntry(connection, node, node.SpawnDefinition.CollectionEntryId, onRecorded: () =>
        {
            node.HideFromCollector(player);

            _questManager.OnEvent(player, new NodeGatheredEvent(node));
        });

        // Already stored for this character (a relog raced the click, or two clicks landed together): the in-memory
        // set is right either way; just stop showing the coin.
        if (result == EntryResult.AlreadyStored)
            node.HideFromCollector(player);

        return result != EntryResult.Failed;
    }

    private enum EntryResult
    {
        Recorded,
        AlreadyCollected,
        AlreadyStored,
        UnknownEntry,
        Failed
    }

    /// <summary>
    /// Saves a directly collected entry for the player and tells the client, with the collection's reward when the
    /// entry finishes it (paid once, <see cref="CollectionCompletion"/>). <paramref name="onRecorded"/> runs once the
    /// entry is saved, before the client hears of it.
    /// </summary>
    private static EntryResult TryRecordCollectionEntry(GatewayConnection connection, CollectionNode node, int entryId,
        Action? onRecorded = null)
    {
        var player = connection.Player;

        if (!_resourceManager.Collections.TryGetEntry(entryId, out var match))
        {
            _logger.LogWarning("Collection node {nodeId} ({type}) names unknown collection entry {entryId}.",
                node.SpawnDefinition.Id, node.TypeDefinition.Key, entryId);
            return EntryResult.UnknownEntry;
        }

        var definition = match.Definition;
        var progress = CollectionProgress.From(player);

        // The set is the live one on the player, so adding here also claims the entry against a second click
        // before the database answers.
        if (!player.CollectedCollectionEntries.TryAdd(entryId))
            return EntryResult.AlreadyCollected;

        var grantedRewards = new List<GrantedItem>();
        var completed = false;
        ExperienceGain? experience = null;

        try
        {
            using var dbContext = _dbContextFactory.CreateDbContext();
            var dbCharacter = dbContext.Characters
                .Include(character => character.Items)
                .SingleOrDefault(character => character.Id == player.CharacterId);

            if (dbCharacter is null)
            {
                player.CollectedCollectionEntries.TryRemove(entryId);
                return EntryResult.AlreadyCollected;
            }

            dbCharacter.CollectionEntries.Add(new DbCharacterCollectionEntry { EntryId = entryId });

            // The progress now includes the entry, so this is "complete after this pickup". It pays once.
            completed = definition.IsComplete(progress) &&
                CollectionCompletion.TryRecord(dbContext, _resourceManager.RankLevels, player.CharacterId, definition,
                    out experience);

            if (completed)
                grantedRewards = GrantRewardItems(dbCharacter, definition);

            dbContext.SaveChanges();
        }
        catch (DbUpdateException ex)
        {
            // Already stored for this character (a relog raced the click, or two clicks landed together). The
            // in-memory set is right either way.
            _logger.LogDebug(ex, "Collection entry {entryId} was already stored for character {characterId}.",
                entryId, player.CharacterId);
            return EntryResult.AlreadyStored;
        }
        catch (Exception ex)
        {
            player.CollectedCollectionEntries.TryRemove(entryId);
            _logger.LogError(ex, "Failed to collect node {nodeId} ({type}) for entry {entryId}.",
                node.SpawnDefinition.Id, node.TypeDefinition.Key, entryId);
            return EntryResult.Failed;
        }

        foreach (var granted in grantedRewards)
            SendItemToClient(connection, granted);

        onRecorded?.Invoke();

        // The client has every collection since login (SendSelfToClient), so this only ticks the entry.
        SendCollectionEntryUpdate(connection, definition, match.Entry, match.Index);

        if (completed)
        {
            SendCollectionExperience(connection, definition, experience);
            SendCollectionCompleted(connection, definition, grantedRewards, node.Guid);
        }

        return EntryResult.Recorded;
    }

    private static bool HandleItemDropNode(GatewayConnection connection, CollectionNode node)
    {
        var player = connection.Player;
        var rewardPersisted = false;
        var nodeCompleted = false;

        try
        {
            var drop = node.PoolDefinition.Table.SelectRandom();
            var itemDefinitionId = drop.ItemDefinitionId;

            if (!_resourceManager.ClientItemDefinitions.TryGetValue(itemDefinitionId, out var itemDefinition))
            {
                _logger.LogError("Collection node type {type} references unknown item definition {itemDefinitionId}.",
                    node.TypeDefinition.Key, itemDefinitionId);
                node.Release();
                return true;
            }

            var progress = CollectionProgress.From(player);
            var hasEntry = _resourceManager.Collections.TryGetEntryByItem(itemDefinitionId, out var match);
            var collectionEntryWasCollected = hasEntry && match.Entry.IsCollected(progress);

            using var dbContext = _dbContextFactory.CreateDbContext();
            var dbCharacter = dbContext.Characters
                .Include(character => character.Items)
                .SingleOrDefault(character => character.Id == player.CharacterId);

            if (dbCharacter is null)
            {
                node.Release();
                return true;
            }

            var dropped = AddItemToCharacter(dbCharacter, itemDefinition, ItemTints.Default(itemDefinition));

            // The owned set is the live one from the player, but the client item is only added below; count the
            // drop in by hand to see whether it finishes the collection.
            var ownedAfter = new HashSet<int>(progress.OwnedItemDefinitionIds) { itemDefinitionId };
            var progressAfter = progress with { OwnedItemDefinitionIds = ownedAfter };
            // Holding the items is what finishes it, so it can finish again after one is sold and picked up again;
            // it pays only the first time.
            ExperienceGain? experience = null;
            var completed = hasEntry && !collectionEntryWasCollected && match.Definition.IsComplete(progressAfter) &&
                CollectionCompletion.TryRecord(dbContext, _resourceManager.RankLevels, player.CharacterId,
                    match.Definition, out experience);
            var grantedRewards = completed ? GrantRewardItems(dbCharacter, match.Definition) : [];

            if (dbContext.SaveChanges() <= 0)
            {
                node.Release();
                return true;
            }

            rewardPersisted = true;

            var clientItem = SendItemToClient(connection, dropped);

            foreach (var granted in grantedRewards)
                SendItemToClient(connection, granted);

            node.CompleteCollection();
            nodeCompleted = true;

            _questManager.OnEvent(player, new NodeGatheredEvent(node));

            if (hasEntry && !collectionEntryWasCollected)
            {
                SendCollectionEntryUpdate(connection, match.Definition, match.Entry, match.Index);

                if (completed)
                {
                    SendCollectionExperience(connection, match.Definition, experience);
                    SendCollectionCompleted(connection, match.Definition, grantedRewards, node.Guid);
                }
            }
            else
            {
                SendCollectionRewardToast(connection, clientItem, itemDefinition, node);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to collect node {nodeId} ({type}).", node.SpawnDefinition.Id, node.TypeDefinition.Key);

            if (rewardPersisted && !nodeCompleted)
                node.CompleteCollection();
            else if (!rewardPersisted)
                node.Release();

            return false;
        }
    }

    private readonly record struct GrantedItem(DbItem Item, ClientItemDefinition Definition, bool Created);

    /// <summary>
    /// Adds one of the item to the character's rows (not yet saved): a new row, or one more on the stack.
    /// </summary>
    private static GrantedItem AddItemToCharacter(DbCharacter dbCharacter, ClientItemDefinition itemDefinition, int tint)
    {
        var dbItem = dbCharacter.Items.SingleOrDefault(item => item.Definition == itemDefinition.Id && item.Tint == tint);

        if (dbItem is not null)
        {
            dbItem.Count++;
            return new GrantedItem(dbItem, itemDefinition, Created: false);
        }

        dbItem = new DbItem
        {
            Id = dbCharacter.Items.Select(item => item.Id).DefaultIfEmpty(0).Max() + 1,
            Definition = itemDefinition.Id,
            Count = 1,
            Tint = tint
        };

        dbCharacter.Items.Add(dbItem);

        return new GrantedItem(dbItem, itemDefinition, Created: true);
    }

    /// <summary>
    /// The collection's reward items, added to the character's rows (not yet saved). Its stars are staged by
    /// <see cref="CollectionCompletion.TryRecord"/>; the coins in a collection's reward are not paid: the economy is
    /// a later task.
    /// </summary>
    private static List<GrantedItem> GrantRewardItems(DbCharacter dbCharacter, CollectionDefinition definition)
    {
        var gender = dbCharacter.Gender;

        var granted = new List<GrantedItem>();

        foreach (var itemDefinitionId in definition.RewardItemIdsFor(gender))
        {
            if (!_resourceManager.ClientItemDefinitions.TryGetValue(itemDefinitionId, out var itemDefinition))
            {
                _logger.LogError("Collection {collectionId} rewards unknown item definition {itemDefinitionId}.",
                    definition.Id, itemDefinitionId);
                continue;
            }

            itemDefinition = _resourceManager.ClientItemDefinitions.ForGender(itemDefinition, gender);

            granted.Add(AddItemToCharacter(dbCharacter, itemDefinition, ItemTints.Default(itemDefinition)));
        }

        return granted;
    }

    /// <summary>
    /// Mirrors a saved item row into the player's inventory and tells the client.
    /// </summary>
    private static ClientItem SendItemToClient(GatewayConnection connection, GrantedItem granted)
    {
        var dbItem = granted.Item;
        var clientItem = connection.Player.Items.SingleOrDefault(item =>
            item.Definition == dbItem.Definition && item.Tint == dbItem.Tint);

        if (clientItem is null)
        {
            clientItem = new ClientItem
            {
                Id = dbItem.Id,
                Definition = dbItem.Definition,
                Count = dbItem.Count,
                Tint = dbItem.Tint
            };

            connection.Player.Items.Add(clientItem);

            using var writer = new PacketWriter();
            clientItem.Serialize(writer);
            granted.Definition.Serialize(writer);

            connection.SendTunneled(new ClientUpdatePacketItemAdd { Payload = writer.Buffer });
        }
        else
        {
            clientItem.Count = dbItem.Count;
            connection.SendTunneled(new ClientUpdatePacketItemUpdate
            {
                ItemGuid = clientItem.Id,
                Count = clientItem.Count
            });
        }

        return clientItem;
    }

    private static ClientItemDefinition? LookupItemDefinition(int itemDefinitionId)
    {
        return _resourceManager.ClientItemDefinitions.TryGetValue(itemDefinitionId, out var definition) ? definition : null;
    }

    private static void SendCollectionEntryUpdate(GatewayConnection connection, CollectionDefinition definition,
        CollectionEntryDefinition entryDefinition, int index)
    {
        var entry = definition.CreateClientCollectionEntry(entryDefinition, index, true);

        connection.SendTunneled(new ClientUpdatePacketCollectionAddEntry
        {
            DefinitionId = entry.DefinitionId,
            IconId = entry.IconId,
            IconTintId = entry.IconTintId,
            NameId = entry.NameId,
            CollectionId = entry.CollectionId,
            Index = entry.Index,
            Unknown = entry.Unknown,
            Collected = entry.Collected
        });
    }

    /// <summary>
    /// The saved stars of a finished collection, on the level bar of the job they went to. The celebration shows the
    /// number. Without a job to take them (most characters don't have the Medic job that the Briarwood mushrooms
    /// pay), nothing was paid.
    /// </summary>
    private static void SendCollectionExperience(GatewayConnection connection, CollectionDefinition definition,
        ExperienceGain? experience)
    {
        if (experience is { } gain)
        {
            RewardHelper.SendExperience(_resourceManager.RankLevels, _logger, connection.Player, gain);
            return;
        }

        if (definition.RewardExperience > 0)
        {
            _logger.LogInformation("Collection {collectionId}'s {stars} stars for profile {profileId} were not paid to " +
                "character {characterId}: it doesn't have that job, or the job is at the top level.",
                definition.Id, definition.RewardExperience, definition.RewardProfileId, connection.Player.CharacterId);
        }
    }

    /// <summary>
    /// The reward celebration for a finished collection: the collection's reward bundle, with the item guids the
    /// character just received, the way the quest turn-in and the pickup toast use the same packet.
    /// </summary>
    private static void SendCollectionCompleted(GatewayConnection connection, CollectionDefinition definition,
        IReadOnlyList<GrantedItem> grantedRewards, ulong sourceGuid)
    {
        if (!definition.ShowsCompletionWindow)
            return;

        var packet = new RewardBundlePacket();
        var bundle = packet.RewardBundle;

        bundle.Success = true;
        bundle.SourceGuid = sourceGuid;
        bundle.PlayerGuid = connection.Player.Guid;

        // The same gender fitting as the grant, so each entry finds the item the player actually received.
        var gender = connection.Player.Gender;
        definition.FillRewardBundle(bundle,
            itemDefinitionId => LookupItemDefinition(itemDefinitionId) is { } item
                ? _resourceManager.ClientItemDefinitions.ForGender(item, gender)
                : null,
            gender);

        foreach (var entry in bundle.Entries.OfType<RewardBundleEntryItem>())
        {
            var granted = grantedRewards.FirstOrDefault(candidate => candidate.Item.Definition == entry.DefinitionId);

            if (granted.Item is null)
                continue;

            entry.Tint = granted.Item.Tint;
            entry.ItemGuid = granted.Item.Id;
        }

        connection.SendTunneled(packet);
    }

    private static void SendCollectionRewardToast(GatewayConnection connection, ClientItem clientItem,
        ClientItemDefinition itemDefinition, CollectionNode node)
    {
        var notificationId = Environment.TickCount & int.MaxValue;

        var packet = new RewardBundlePacket();
        packet.RewardBundle.DescriptionId = itemDefinition.DescriptionId;
        packet.RewardBundle.SourceGuid = node.Guid ^ (uint)notificationId;
        packet.RewardBundle.PlayerGuid = connection.Player.Guid;
        packet.RewardBundle.IconId = itemDefinition.Icon.Id;
        packet.RewardBundle.NameId = itemDefinition.NameId;
        packet.RewardBundle.Entries.Add(new RewardBundleEntryItem
        {
            IconId = itemDefinition.Icon.Id,
            NameId = itemDefinition.NameId,
            DefinitionId = clientItem.Definition,
            Tint = clientItem.Tint,
            ItemGuid = clientItem.Id
        });

        connection.SendTunneled(packet);
    }
}
