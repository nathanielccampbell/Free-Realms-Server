using System;
using System.Linq;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Core.Helpers;
using Sanctuary.Database;
using Sanctuary.Game;
using Sanctuary.Game.Helpers;
using Sanctuary.Gateway.Helpers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class ChangeNameRequestPacketHandler
{
    private static ILogger _logger = null!;
    private static IZoneManager _zoneManager = null!;
    private static IDbContextFactory<DatabaseContext> _dbContextFactory = null!;
    private static IResourceManager _resourceManager = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(ChangeNameRequestPacketHandler));

        _zoneManager = serviceProvider.GetRequiredService<IZoneManager>();
        _dbContextFactory = serviceProvider.GetRequiredService<IDbContextFactory<DatabaseContext>>();
        _resourceManager = serviceProvider.GetRequiredService<IResourceManager>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!NameChangeChangeNameRequest.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(NameChangeChangeNameRequest));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(NameChangeChangeNameRequest), packet);

        var nameChangeResponsePacket = new NameChangeResponsePacket
        {
            Type = (NameChangeType)packet.NameType,
            Guid = packet.TargetId,
            Name = packet.Name.ToNameData()
        };

        if ((NameChangeType)packet.NameType == NameChangeType.Guild)
        {
            nameChangeResponsePacket.Result = OnChangeGuildName(connection, packet);

            connection.SendTunneled(nameChangeResponsePacket);

            return true;
        }

        if (connection.Player.Guid != packet.TargetId)
        {
            _logger.LogError("Invalid player guid. {guid}", packet.TargetId);

            nameChangeResponsePacket.Result = ChangeNameResponse.Error;

            connection.SendTunneled(nameChangeResponsePacket);

            return true;
        }

        nameChangeResponsePacket.Result = (NameChangeType)packet.NameType switch
        {
            NameChangeType.Character => OnChangeCharacterName(connection, packet),
            _ => ChangeNameResponse.Error
        };

        connection.SendTunneled(nameChangeResponsePacket);

        return true;
    }

    private static ChangeNameResponse OnChangeCharacterName(GatewayConnection connection, NameChangeChangeNameRequest packet)
    {
        // The same rules as at creation and in the name check (CharacterNameRules).
        if (CharacterNameRules.Check(packet.Name.FirstName, packet.Name.LastName, _resourceManager.NameFilter) != CharacterNameProblem.None)
            return ChangeNameResponse.Error;

        using var dbContext = _dbContextFactory.CreateDbContext();

        var dbCharacter = dbContext.Characters.FirstOrDefault(x => x.Id == GuidHelper.GetPlayerId(connection.Player.Guid));

        if (dbCharacter is null)
            return ChangeNameResponse.Error;

        var now = DateTimeOffset.UtcNow;
        var cooldown = RenameCooldown.Remaining(dbCharacter.LastRenamed, now);
        if (cooldown > TimeSpan.Zero)
        {
            ChatHelper.SendSystemMessage(connection.Player, RenameCooldown.Message(cooldown));
            return ChangeNameResponse.ServiceUnavailable;
        }

        var taken = dbContext.Characters.Any(x => x.FirstName == packet.Name.FirstName && x.LastName == packet.Name.LastName);
        if (taken)
            return ChangeNameResponse.Error;

        dbCharacter.FirstName = packet.Name.FirstName;
        dbCharacter.LastName = packet.Name.LastName;
        dbCharacter.LastRenamed = now;

        if (dbContext.SaveChanges() <= 0)
            return ChangeNameResponse.Error;

        connection.Player.Name.FirstName = packet.Name.FirstName;
        connection.Player.Name.LastName = packet.Name.LastName;

        var playerUpdatePacketRenamePlayer = new PlayerUpdatePacketRenamePlayer();

        playerUpdatePacketRenamePlayer.Guid = connection.Player.Guid;
        playerUpdatePacketRenamePlayer.Name = connection.Player.Name;

        connection.Player.SendTunneledToVisible(playerUpdatePacketRenamePlayer, true);

        var friendRenamePacket = new FriendRenamePacket
        {
            Guid = connection.Player.Guid,
            Name = connection.Player.Name.FullName
        };

        foreach (var friend in connection.Player.Friends)
        {
            if (!_zoneManager.TryGetPlayer(friend.Guid, out var friendPlayer))
                continue;

            friendPlayer.SendTunneled(friendRenamePacket);
        }

        return ChangeNameResponse.Pending;
    }

    private static ChangeNameResponse OnChangeGuildName(GatewayConnection connection, NameChangeChangeNameRequest packet)
    {
        if (connection.Player.GuildData is null)
            return ChangeNameResponse.Error;

        var guildGuid = connection.Player.GuildData.Guid;
        var guildName = GuildHelper.NormalizeName(packet.Name.ToNameData().FullName);

        if (!GuildHelper.IsValidName(guildName))
            return ChangeNameResponse.Error;

        if (GuildHelper.IsRefused(guildName, _resourceManager.NameFilter))
            return ChangeNameResponse.Error;

        using var dbContext = _dbContextFactory.CreateDbContext();

        var role = GuildHelper.GetMemberRole(dbContext, guildGuid, connection.Player.Guid);

        if (!GuildHelper.IsLeaderRole(role))
            return ChangeNameResponse.Error;

        if (GuildHelper.IsNameTaken(dbContext, guildGuid, guildName))
            return ChangeNameResponse.Error;

        if (!GuildHelper.ApplyRename(_zoneManager, dbContext, connection, guildGuid, guildName, out _))
            return ChangeNameResponse.Error;

        return ChangeNameResponse.Pending;
    }
}
