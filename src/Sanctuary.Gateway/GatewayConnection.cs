using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Text;
using System.Threading;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Sanctuary.Core.Configuration;
using Sanctuary.Core.Cryptography;
using Sanctuary.Core.Helpers;
using Sanctuary.Core.IO;
using Sanctuary.Core.Logging;
using Sanctuary.Database;
using Sanctuary.Database.Entities;
using Sanctuary.Game;
using Sanctuary.Game.Collections;
using Sanctuary.Game.Entities;
using Sanctuary.Game.Helpers;
using Sanctuary.Game.Quests;
using Sanctuary.Gateway.Handlers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;
using Sanctuary.UdpLibrary;
using Sanctuary.UdpLibrary.Enumerations;

namespace Sanctuary.Gateway;

public class GatewayConnection : UdpConnection
{
    private readonly ILogger _logger;
    private readonly ClientLogAllowance _logAllowance = new();
    private readonly LoginClient _loginClient;
    private ulong _loginSession;
    private readonly IZoneManager _zoneManager;
    private readonly GatewayServer _gatewayServer;
    private readonly GatewayServerOptions _options;
    private readonly IServiceProvider _serviceProvider;
    private readonly IResourceManager _resourceManager;
    private readonly IDbContextFactory<DatabaseContext> _dbContextFactory;

    /// <summary>
    /// Most database writes one connection may have queued at once (see <see cref="QueueWork"/>). Each equip queues one and
    /// a player clicks a few at a time, so this only stops a client that sends them faster than the database saves them.
    /// </summary>
    public const int MaxQueuedWork = 64;

    private readonly SerialWorkQueue _work = new(MaxQueuedWork);

    private ICipher _cipher;
#pragma warning disable CS0649
    private bool _useEncryption; // Hardcoded in the client.
#pragma warning restore CS0649

    // whether this player's current idle stretch has been logged (PacketClientMetricsHandler)
    internal bool IdleLogged;

    // Player will only be null during login.
    public Player Player { get; private set; } = null!;

    // 1 once the player has been saved for good (SavePlayerOnce).
    private int _playerSaved;

    public string Locale { get; set; } = "en_US";

    public GatewayConnection(ILogger<GatewayConnection> logger, IOptions<GatewayServerOptions> options, IZoneManager zoneManager, LoginClient loginClient, GatewayServer gatewayServer, IResourceManager resourceManager, IServiceProvider serviceProvider, IDbContextFactory<DatabaseContext> dbContextFactory, SocketAddress socketAddress, int connectCode) : base(gatewayServer, socketAddress, connectCode)
    {
        _logger = logger;
        _options = options.Value;
        _loginClient = loginClient;
        _zoneManager = zoneManager;
        _gatewayServer = gatewayServer;
        _resourceManager = resourceManager;
        _serviceProvider = serviceProvider;
        _dbContextFactory = dbContextFactory;

        _cipher = new CipherCCM();
    }

    public ulong LoginSession => _loginSession;

    /// <summary>
    /// Set when login asked to release this session. Runs at the end of <see cref="OnTerminated"/>, after the save,
    /// so the next login of this character can't load data from before it.
    /// </summary>
    public Action? OnReleased { get; set; }

    public void BeginLoginSession()
    {
        _loginSession = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
    }

    public void InitializeCipher(string key)
    {
        _cipher.Initialize(Encoding.ASCII.GetBytes(key));
    }

    public override void OnTerminated()
    {
        var reason = DisconnectReason == DisconnectReason.OtherSideTerminated
            ? OtherSideDisconnectReason
            : DisconnectReason;

        GetStats(out var stats);

        _logger.LogInformation("{connection} disconnected. {reason} (most reliable data waiting for it at once: {pending} KiB)", this, reason, stats.MaxPendingBytes / 1024);

        if (_logAllowance.HeldBack is var heldBack and > 0)
            _logger.LogInformation("{connection}'s packets caused {count} more log lines that were held back.", this, heldBack);

        // Just in case check if player is null.
        if (Player is null)
        {
            OnReleased?.Invoke();
            return;
        }

        var characterId = GuidHelper.GetPlayerId(Player.Guid);

        // Whatever throws here (the save, with the database out of reach for a moment) is logged, and the player still
        // leaves their zone. Before, a throw skipped Player.Dispose, so they stayed in it as a ghost that nothing removed.
        try
        {
            _serviceProvider.GetRequiredService<ITradeManager>().OnDisconnected(Player);

            SendFriendOffline();

            SendGuildMemberOffline();

            // Save before telling login the character is offline, so a quick re-login can't load the data from
            // before this save (upstream OSFR PR #190).
            SavePlayerOnce();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{connection} failed while logging out character {characterId}.", this, characterId);
        }
        finally
        {
            // Even when the save threw: a logout login never hears of leaves the character "already online" there.
            try
            {
                _loginClient.SendCharacterLogout(characterId, _loginSession);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{connection} failed to tell login that character {characterId} logged out.", this, characterId);
            }

            try
            {
                Player.Dispose();
            }
            finally
            {
                // Login waits for this before letting the character in again, so it must always run.
                OnReleased?.Invoke();
            }
        }
    }

    /// <summary>
    /// Whether <see cref="QueueWork"/> takes more work now. A handler checks it before changing anything the work saves,
    /// and refuses the packet if not.
    /// </summary>
    public bool CanQueueWork => !_work.IsFull;

    /// <summary>
    /// Runs database work off the packet thread, after this connection's earlier work. Refused (false) while
    /// <see cref="MaxQueuedWork"/> items wait, so check <see cref="CanQueueWork"/> first.
    /// </summary>
    public bool QueueWork(Action work)
    {
        return _work.TryQueue(work, ex => _logger.LogError(ex, "{connection} queued work failed.", this));
    }

    /// <summary>
    /// Saves the player at the end of their session: at logout, or as the Gateway stops while they're online
    /// (<see cref="GatewayServer.SaveOnlinePlayers"/>). Only the first call saves: a second would add the play time
    /// since login again. A trade can disconnect a player on another thread, so the two may race.
    /// </summary>
    /// <returns>Whether this call saved them.</returns>
    public bool SavePlayerOnce()
    {
        if (Interlocked.Exchange(ref _playerSaved, 1) != 0)
            return false;

        SavePlayerToDatabase();
        return true;
    }

    public override void OnRoutePacket(Span<byte> data)
    {
        // A connection that is closing (a refused login, a logout) handles nothing more. One datagram can carry many
        // packets, and without this each of them would be handled, and logged, in turn.
        if (Status != Status.Connected)
            return;

        if ((!_useEncryption || !_cipher.Decrypt(data, out var finalLength))
            && (_useEncryption || !PacketUtils.UnwrapPacket(data, out finalLength, _cipher)))
        {
            _logger.LogError("{connection} failed to unwrap/decrypt packet. ( Data: {data} )", this, PacketLog.Hex(data));

            // a real client never sends one of these, so repeated ones disconnect it (and stop it filling the log)
            ReportFault();
            return;
        }

        // Lines the handlers log while handling this packet count against this connection's share (ClientLogAllowance).
        using (ClientLogScope.Enter(_logAllowance, this))
            OnHandlePacket(data.Slice(0, finalLength));
    }

    private void OnHandlePacket(Span<byte> data)
    {
        var reader = new PacketReader(data);

        if (!reader.TryRead(out short opCode))
            return;

        bool handled;

        // The try-catch here only applies to release mode, where we don't want an unhandled
        // exception in a single packet to crash the entire server.
        // Crashing is fine in debug mode; that way it's not missed and we can fix it properly.

#if !DEBUG
        try
        {
#endif
            handled = opCode switch
            {
                PacketLogin.OpCode => PacketLoginHandler.HandlePacket(this, data),
                PacketTunneledClientPacket.OpCode => PacketTunneledClientPacketHandler.HandlePacket(this, data),
                PacketTunneledClientWorldPacket.OpCode => PacketTunneledClientWorldPacketHandler.HandlePacket(this, data),
                _ => false
            };
#if !DEBUG
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{connection} threw an unhandled exception while handling packet. ( OpCode: {opcode}, Data: {data} )", this, opCode, PacketLog.Hex(data));

            // one exception is a bug to fix; a connection that keeps causing them is disconnected (see UdpParams.FaultLimit)
            ReportFault();
            return;
        }
#endif

#if DEBUG
        if (!handled)
        {
            _logger.LogWarning("{connection} received an unhandled packet. ( OpCode: {opcode}, Data: {data} )", this, opCode, PacketLog.Hex(data));
        }
#endif
    }

    // Anyone who knows this connection's address can send it packets that fail their CRC check, as fast as they like, so
    // a line for each would let them fill the disk: the first is logged, then one a minute at most, with the count so far.
    private const int CrcRejectLogInterval = 60000;

    // when OnCrcReject last logged (Environment.TickCount64), 0 = never
    private long _crcRejectLoggedAt;

    public override void OnCrcReject(Span<byte> data)
    {
        var now = Environment.TickCount64;

        if (_crcRejectLoggedAt != 0 && now - _crcRejectLoggedAt < CrcRejectLogInterval)
            return;

        _crcRejectLoggedAt = now;

        GetStats(out var stats);

        _logger.LogError("[CrcReject] Guid: {guid}, Data: {data} ({count} from this connection so far, logged once a minute at most)", Player?.Guid, PacketLog.Hex(data), stats.CrcRejectedPackets);
    }

    public override void OnPacketCorrupt(Span<byte> data, UdpCorruptionReason reason)
    {
        _logger.LogError("[PacketCorrupt] Guid: {guid}, Reason: {reason}, Data: {data}", Player?.Guid, reason, PacketLog.Hex(data));
    }

    public void SendTunneled(ISerializablePacket serializablePacket, bool reliable = true, bool secure = false)
    {
        var packetTunneledClientPacket = new PacketTunneledClientPacket
        {
            Payload = serializablePacket.Serialize()
        };

        Send(packetTunneledClientPacket, reliable, secure);
    }

    public void Send(ISerializablePacket serializablePacket, bool reliable = true, bool secure = false)
    {
        var data = serializablePacket.Serialize();

        if (secure)
            InternalSendSecure(data);
        else
            InternalSend(data, reliable);
    }

    private void InternalSend(Span<byte> data, bool reliable)
    {
        if (_useEncryption)
        {
            InternalSendSecure(data);
            return;
        }

        Send(reliable ? UdpChannel.Reliable1 : UdpChannel.Unreliable, data);
    }

    private void InternalSendSecure(Span<byte> data)
    {
        if (_cipher is null || !_cipher.IsInitialized)
            return;

        using var writer = new PacketWriter();

        if (_useEncryption)
        {
            if (!_cipher.Encrypt(data, writer))
                return;
        }
        else
        {
            if (!PacketUtils.WrapPacket(data, writer, true, _cipher))
                return;
        }

        Send(UdpChannel.Reliable1, writer.Buffer);
    }

    public bool CreatePlayerFromDatabase(DbCharacter dbCharacter)
    {
        var startingZone = _zoneManager.StartingZone;

        if (!startingZone.TryCreatePlayer(GuidHelper.GetPlayerGuid(dbCharacter.Id), this, out var player))
        {
            _logger.LogError("Failed to create player entity.");
            return false;
        }

        Player = player;
        player.LoginStartedAt = DateTimeOffset.UtcNow;
        player.SecondsSinceLastLogin = WelcomeScreenHelper.SecondsSinceLastLogin(dbCharacter.LastLogin, player.LoginStartedAt);

        // Start - ClientPcData

        Player.Model = dbCharacter.Model;

        Player.Head = dbCharacter.Head;
        Player.HeadId = dbCharacter.HeadId;

        Player.Hair = dbCharacter.Hair;
        Player.HairId = dbCharacter.HairId;

        Player.HairColor = dbCharacter.HairColor;
        Player.EyeColor = dbCharacter.EyeColor;

        Player.SkinTone = dbCharacter.SkinTone;
        Player.SkinToneId = dbCharacter.SkinToneId;

        Player.FacePaint = dbCharacter.FacePaint;
        Player.FacePaintId = dbCharacter.FacePaintId ?? 0;

        Player.ModelCustomization = dbCharacter.ModelCustomization;
        Player.ModelCustomizationId = dbCharacter.ModelCustomizationId ?? 0;

        var position = dbCharacter.PositionX.HasValue && dbCharacter.PositionY.HasValue && dbCharacter.PositionZ.HasValue
            ? new Vector4(dbCharacter.PositionX.Value, dbCharacter.PositionY.Value, dbCharacter.PositionZ.Value, 1f)
            : startingZone.SpawnPosition;

        var rotation = dbCharacter.RotationX.HasValue && dbCharacter.RotationZ.HasValue
            ? new Quaternion(dbCharacter.RotationX.Value, 0f, dbCharacter.RotationZ.Value, 0f)
            : startingZone.SpawnRotation;

        if (startingZone.IsOutOfBounds(position))
        {
            _logger.LogWarning("{name} was saved out of bounds at {position}, moving to the zone spawn.", dbCharacter.FullName, position);

            position = startingZone.SpawnPosition;
            rotation = startingZone.SpawnRotation;
        }

        Player.UpdatePosition(position, rotation);

        Player.Name.FirstName = dbCharacter.FirstName;
        Player.Name.LastName = dbCharacter.LastName ?? string.Empty;

        Player.Coins = dbCharacter.Coins;

        Player.CharacterId = dbCharacter.Id;
        Player.UserId = dbCharacter.UserId;

        Player.Quests.ActiveQuestId = dbCharacter.ActiveQuestId ?? 0;

        foreach (var dbQuest in dbCharacter.Quests)
        {
            if (dbQuest.Completed)
            {
                Player.Quests.AddCompleted(dbQuest.QuestId);
                continue;
            }

            if (!_resourceManager.Quests.TryGet(dbQuest.QuestId, out var questDefinition))
            {
                _logger.LogWarning("Character {character} has quest {quest} in progress, but it no longer exists. Skipping it.",
                    dbCharacter.Id, dbQuest.QuestId);
                continue;
            }

            var questProgress = new QuestProgress(dbQuest.QuestId) { Started = dbQuest.Started };
            Player.Quests.Add(questProgress);

            var goalIndex = dbQuest.CurrentGoalId == QuestManager.AllGoalsDoneGoalId
                ? questDefinition.Goals.Count
                : questDefinition.Goals.FindIndex(goal => goal.NameId == dbQuest.CurrentGoalId);

            if (goalIndex < 0)
            {
                _logger.LogWarning("Character {character} was on goal {goal} of quest {quest}, which no longer has that goal. Restarting the quest from its first goal.",
                    dbCharacter.Id, dbQuest.CurrentGoalId, dbQuest.QuestId);
                questProgress.StartStep(questDefinition, 0);
                continue;
            }

            questProgress.StartStep(questDefinition, questDefinition.StepStartOf(goalIndex));

            foreach (var progress in dbQuest.Progress)
            {
                var progressGoalIndex = questDefinition.Goals.FindIndex(goal => goal.NameId == progress.GoalId);
                if (!questProgress.OpenGoals.TryGetValue(progressGoalIndex, out var goalProgress))
                    continue;

                if (progress.Count == QuestManager.GoalDoneCount)
                    questProgress.FinishGoal(questDefinition, progressGoalIndex);
                else
                    goalProgress.Load(progress.TargetId, progress.Count);
            }
        }

        foreach (var dbEntry in dbCharacter.CollectionEntries)
            Player.CollectedCollectionEntries.TryAdd(dbEntry.EntryId);

        Player.Birthday = dbCharacter.Created;
        Player.LastWheelSpin = dbCharacter.LastWheelSpin;
        Player.PlayTime = dbCharacter.PlayTime;

        // Everyone is a member, whatever an older character row says.
        Player.MembershipStatus = Membership.MemberStatus;
        Player.ShowMemberNagScreen = _options.ShowMemberNagScreen;

        foreach (var dbProfile in dbCharacter.Profiles)
        {
            if (!_resourceManager.Profiles.TryGetValue(dbProfile.Id, out var profileData))
                continue;

            ProfileHelper.AddClientProfile(Player, ProfileHelper.CreateClientProfile(profileData, dbProfile, _resourceManager));
        }

        if (Player.Profiles.Count == 0)
        {
            _logger.LogError("Character {id} has no valid profiles.", dbCharacter.Id);
            return false;
        }

        if (!Player.Profiles.Any(x => x.Id == dbCharacter.ActiveProfileId))
        {
            _logger.LogWarning(
                "Character {id} has invalid ActiveProfileId {profileId}; using first profile.",
                dbCharacter.Id,
                dbCharacter.ActiveProfileId);

            dbCharacter.ActiveProfileId = Player.Profiles[0].Id;
        }

        Player.ActiveProfileId = dbCharacter.ActiveProfileId;

        foreach (var dbItem in dbCharacter.Items)
        {
            Player.Items.Add(new ClientItem
            {
                Id = dbItem.Id,
                Tint = dbItem.Tint,
                Count = dbItem.Count,
                Definition = dbItem.Definition
            });
        }

        Player.Gender = dbCharacter.Gender;

        foreach (var dbMount in dbCharacter.Mounts)
        {
            if (!_resourceManager.Mounts.TryGetValue(dbMount.Definition, out var mountDefinition))
                continue;

            Player.Mounts.Add(new PacketMountInfo
            {
                Id = dbMount.Id,
                Definition = mountDefinition.Id,
                NameId = mountDefinition.NameId,
                ImageSetId = mountDefinition.ImageSetId,
                TintId = dbMount.Tint,
                TintAlias = mountDefinition.TintAlias,
                MembersOnly = mountDefinition.MembersOnly,
                IsUpgradable = mountDefinition.IsUpgradable,
                IsUpgraded = dbMount.IsUpgraded,
            });
        }

        foreach (var dbPet in dbCharacter.Pets)
        {
            if (!_resourceManager.ClientItemDefinitions.TryGetValue(dbPet.Definition, out var clientItemDefinition) ||
                !PetHelper.TryGetModel(_resourceManager, clientItemDefinition, out var modelDefinition))
            {
                continue;
            }

            PetHelper.AddPet(Player, _resourceManager, dbPet, clientItemDefinition, modelDefinition);
        }

        // TODO

        // Start - Store on DB

        var clientActionBar = new ClientActionBar();

        clientActionBar.Id = 2; // ItemActionBar

        for (var slot = 0; slot < Player.ItemActionBarSlotCount; slot++)
            clientActionBar.Slots.Add(slot, new ActionBarSlot() { IsEmpty = true });

        Player.ActionBars.Add(clientActionBar.Id, clientActionBar);
        // End - Store on DB

        foreach (var dbTitle in dbCharacter.Titles)
        {
            if (!_resourceManager.PlayerTitles.TryGetValue(dbTitle.Id, out var playerTitle))
                continue;

            Player.Titles.Add(playerTitle);
        }

        Player.ActiveTitle = dbCharacter.ActiveTitleId ?? 0;

        Player.VipRank = dbCharacter.VipRank;

        // End ClientPcData

        Player.ChatBubbleForegroundColor = dbCharacter.ChatBubbleForegroundColor;
        Player.ChatBubbleBackgroundColor = dbCharacter.ChatBubbleBackgroundColor;
        Player.ChatBubbleSize = dbCharacter.ChatBubbleSize;

        Player.IsAdmin = dbCharacter.User.IsAdmin;
        Player.IsMod = dbCharacter.User.IsMod;
        Player.MutedUntil = dbCharacter.User.MutedUntil;

        foreach (var dbFriend in dbCharacter.Friends)
        {
            var friendData = new FriendData
            {
                Name =
                {
                    FirstName = dbFriend.FriendCharacter.FirstName,
                    LastName = dbFriend.FriendCharacter.LastName ?? string.Empty
                },
                Guid = GuidHelper.GetPlayerGuid(dbFriend.FriendCharacterId),
                IsLocal = true,
                IsInStaticZone = true
            };

            if (_zoneManager.TryGetPlayer(GuidHelper.GetPlayerGuid(dbFriend.FriendCharacterId), out var friendPlayer))
            {
                friendData.Online = true;

                friendData.Status.ProfileId = friendPlayer.ActiveProfile.Id;
                friendData.Status.ProfileRank = friendPlayer.ActiveProfile.Rank;
                friendData.Status.ProfileIconId = friendPlayer.ActiveProfile.Icon;
                friendData.Status.ProfileNameId = friendPlayer.ActiveProfile.NameId;
                friendData.Status.ProfileBackgroundImageId = friendPlayer.ActiveProfile.BadgeImageSet;
            }

            Player.Friends.Add(friendData);
        }

        foreach (var dbIgnore in dbCharacter.Ignores)
        {
            var ignoreData = new IgnoreData
            {
                Guid = GuidHelper.GetPlayerGuid(dbIgnore.IgnoreCharacterId),
                Name = dbIgnore.IgnoreCharacter.FullName
            };

            Player.Ignores.Add(ignoreData);
        }

        Player.StationCash = dbCharacter.StationCash;

        if (dbCharacter.GuildMember?.Guild is { } dbGuild)
        {
            var guildData = new GuildData
            {
                Guid = GuidHelper.GetGuildGuid(dbGuild.Id),

                Name = dbGuild.Name,

                CanRenameGuild = true,

                MaxMembers = dbGuild.MaxMembers
            };

            foreach (var dbGuildMember in dbGuild.Members)
            {
                var memberGuid = GuidHelper.GetPlayerGuid(dbGuildMember.Id);

                var guildMember = new GuildMember
                {
                    Guid = memberGuid,

                    Role = dbGuildMember.Role,

                    Name =
                    {
                        FirstName = dbGuildMember.Character.FirstName,
                        LastName = dbGuildMember.Character.LastName ?? string.Empty
                    }
                };

                if (_zoneManager.TryGetPlayer(memberGuid, out var memberPlayer))
                {
                    guildMember.Online = true;

                    guildMember.WorldId = memberPlayer.Zone.Id;

                    guildMember.ProfileId = memberPlayer.ActiveProfileId;
                    guildMember.ProfileRank = memberPlayer.ActiveProfile.Rank;
                }

                guildData.Members.Add(memberGuid, guildMember);
            }

            player.GuildData = guildData;
        }

        return true;
    }

    private void SavePlayerToDatabase()
    {
        using var dbContext = _dbContextFactory.CreateDbContext();

        var dbCharacter = dbContext.Characters.FirstOrDefault(x => x.Id == GuidHelper.GetPlayerId(Player.Guid));

        if (dbCharacter is null)
        {
            _logger.LogError("Failed to get character data from database.");
            return;
        }

        // Start - ClientPcData

        Vector4 position;
        Quaternion rotation;

        if (Player.Zone == _zoneManager.StartingZone)
        {
            position = Player.Zone.IsOutOfBounds(Player.Position) ? _zoneManager.StartingZone.SpawnPosition : Player.Position;
            rotation = Player.Zone.IsOutOfBounds(Player.Position) ? _zoneManager.StartingZone.SpawnRotation : Player.Rotation;
        }
        else
        {
            position = Player.StartingZonePosition;
            rotation = Player.StartingZoneRotation;
        }

        // Evergrove: MariaDB refuses a float it can't store, an infinity or one as large as float.MaxValue, and a failed
        // save here stopped the whole Gateway. The packet handlers refuse such positions and rotations from the client;
        // in case one gets here another way, a position outside the world or a rotation beyond any real one is saved as
        // nothing, as NaN already was, and the next login uses the spawn point's instead.
        var savePosition = Positions.IsInWorld(position);
        var saveRotation = Positions.IsWithinRotationLimit(rotation);

        dbCharacter.PositionX = savePosition ? position.X : null;
        dbCharacter.PositionY = savePosition ? position.Y : null;
        dbCharacter.PositionZ = savePosition ? position.Z : null;

        dbCharacter.RotationX = saveRotation ? rotation.X : null;
        dbCharacter.RotationZ = saveRotation ? rotation.Z : null;

        dbCharacter.ActiveProfileId = Player.ActiveProfileId;

        dbCharacter.ActiveTitleId = Player.ActiveTitle;

        dbCharacter.PlayTime += (int)Math.Max(0, (DateTimeOffset.UtcNow - Player.LoginStartedAt).TotalMinutes);

        // End ClientPcData

        dbCharacter.ChatBubbleForegroundColor = Player.ChatBubbleForegroundColor;
        dbCharacter.ChatBubbleBackgroundColor = Player.ChatBubbleBackgroundColor;
        dbCharacter.ChatBubbleSize = Player.ChatBubbleSize;

        foreach (var dbPet in dbContext.Pets.Where(pet => pet.CharacterId == dbCharacter.Id))
            PetHelper.SavePetState(Player, dbPet);

        // The quest the player tracks. Picking one in the quest helper changes it in memory only (one packet per
        // click); accepting a quest writes it at once.
        dbCharacter.ActiveQuestId = Player.Quests.ActiveQuestId != 0 ? Player.Quests.ActiveQuestId : null;

        // SaveChanges returns the rows changed. Zero means nothing changed since the last save (a quick relog, or
        // logging out inside a house), not a failure; a real failure throws.
        if (dbContext.SaveChanges() == 0)
            _logger.LogDebug("No character changes to save for {Character}.", dbCharacter.Id);
    }

    public void SendInitializationParameters()
    {
        var packetInitializationParameters = new PacketInitializationParameters();

        packetInitializationParameters.Environment = _options.Environment;

        SendTunneled(packetInitializationParameters);
    }

    public void SendZoneDetails()
    {
        var packetSendZoneDetails = new PacketSendZoneDetails
        {
            Name = Player.Zone.Name,
            Id = Player.Zone.Id
        };

        SendTunneled(packetSendZoneDetails);
    }

    public void ClientGameSettings()
    {
        var packetClientGameSettings = new PacketClientGameSettings
        {
            Unknown = 4,
            Unknown2 = 7,
            PowerHourEffectTag = 268,
            Unknown4 = true,
            GameTimeScalar = 1.0f
        };

        SendTunneled(packetClientGameSettings);
    }

    public void SendItemDefinitions()
    {
        var clientItemDefinitions = new List<ClientItemDefinition>();

        foreach (var item in Player.Items)
        {
            if (!_resourceManager.ClientItemDefinitions.TryGetValue(item.Definition, out var clientItemDefinition))
                continue;

            clientItemDefinitions.Add(clientItemDefinition);

            // The coin store push skips these: a definition the client gets again replaces the one it holds, and the
            // player's own items, equipped ones included, already have theirs (FreeRealms.exe FUN_00a3c290).
            Player.SentCoinStoreItemDefinitionIds.TryAdd(clientItemDefinition.Id);
        }

        using var writer = new PacketWriter();

        writer.Write(clientItemDefinitions);

        var playerUpdatePacketItemDefinitions = new PlayerUpdatePacketItemDefinitions();

        playerUpdatePacketItemDefinitions.Payload = writer.Buffer;

        SendTunneled(playerUpdatePacketItemDefinitions);
    }

    public void SendSelfToClient()
    {
        Player.Collections = _resourceManager.Collections.CreateClientCollections(Player.Guid,
            CollectionProgress.From(Player), LookupRewardForPlayer, Player.Gender);

        Player.QuestData = _serviceProvider.GetRequiredService<IQuestManager>().GetClientQuestData(Player);

        var packetSendSelfToClient = new PacketSendSelfToClient();

        packetSendSelfToClient.Payload = Player.Serialize();

        SendTunneled(packetSendSelfToClient);
    }

    /// <summary>A collection reward as this player gets it: the version for their gender (the book's preview).</summary>
    private ClientItemDefinition? LookupRewardForPlayer(int itemDefinitionId)
    {
        return LookupItemDefinition(itemDefinitionId) is { } definition
            ? _resourceManager.ClientItemDefinitions.ForGender(definition, Player.Gender)
            : null;
    }

    private ClientItemDefinition? LookupItemDefinition(int itemDefinitionId)
    {
        return _resourceManager.ClientItemDefinitions.TryGetValue(itemDefinitionId, out var definition) ? definition : null;
    }

    public void SendFriendOffline()
    {
        var friendOfflinePacket = new FriendOfflinePacket();

        friendOfflinePacket.Guid = Player.Guid;

        foreach (var friend in Player.Friends)
        {
            if (!_zoneManager.TryGetPlayer(friend.Guid, out var friendPlayer))
                continue;

            var otherFriendPlayer = friendPlayer.Friends.FirstOrDefault(x => x.Guid == Player.Guid);

            if (otherFriendPlayer is null)
                continue;

            otherFriendPlayer.Online = false;

            friendPlayer.SendTunneled(friendOfflinePacket);
        }
    }

    public void SendGuildMemberOffline()
    {
        if (Player.GuildData is null)
            return;

        if (!Player.GuildData.Members.TryGetValue(Player.Guid, out var playerGuildMember))
            return;

        var guildMemberStatusUpdatePacket = new GuildMemberStatusUpdatePacket
        {
            GuildGuid = Player.GuildData.Guid,
            MemberGuid = Player.Guid,

            Name = Player.Name,
            Role = playerGuildMember.Role,
            Online = false,
            Type = 6,
            WorldId = 0,
            ProfileId = Player.ActiveProfileId,
            ProfileRank = Player.ActiveProfile.Rank
        };

        foreach (var guildMember in Player.GuildData.Members)
        {
            if (guildMember.Key == Player.Guid)
                continue;

            if (!_zoneManager.TryGetPlayer(guildMember.Key, out var guildPlayer))
                continue;

            if (guildPlayer.GuildData is null)
                continue;

            if (guildPlayer.GuildData.Members.TryGetValue(Player.Guid, out var onlineMember))
            {
                onlineMember.Online = false;
                onlineMember.Role = playerGuildMember.Role;
                onlineMember.WorldId = 0;
                onlineMember.ProfileId = Player.ActiveProfileId;
                onlineMember.ProfileRank = Player.ActiveProfile.Rank;
            }

            guildPlayer.SendTunneled(guildMemberStatusUpdatePacket);
        }
    }

    #region Packet Compression

    protected override int DecryptUserSupplied(Span<byte> destData, Span<byte> sourceData)
    {
        if (!_options.UseCompression)
            return base.DecryptUserSupplied(destData, sourceData);

        // every compressed packet starts with a flag byte; without one it's corrupt
        if (sourceData.IsEmpty)
            return -1;

        if (sourceData[0] == 1)
        {
            return ZLib.Decompress(sourceData.Slice(1), destData);
        }
        else
        {
            sourceData.Slice(1).CopyTo(destData);

            return sourceData.Length - 1;
        }
    }

    protected override int EncryptUserSupplied(Span<byte> destData, Span<byte> sourceData)
    {
        if (!_options.UseCompression)
            return base.EncryptUserSupplied(destData, sourceData);

        if (sourceData.Length >= 24)
        {
            var compressedLength = ZLib.Compress(sourceData, destData.Slice(1));

            if (compressedLength > 0 && compressedLength < sourceData.Length)
            {
                destData[0] = 1;

                return compressedLength + 1;
            }
        }

        destData[0] = 0;

        sourceData.CopyTo(destData.Slice(1));

        return sourceData.Length + 1;
    }

    #endregion
}
