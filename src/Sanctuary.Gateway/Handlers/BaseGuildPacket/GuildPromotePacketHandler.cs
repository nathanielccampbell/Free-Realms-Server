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
public static class GuildPromotePacketHandler
{
    private static ILogger _logger = null!;
    private static IZoneManager _zoneManager = null!;
    private static IDbContextFactory<DatabaseContext> _dbContextFactory = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(GuildPromotePacketHandler));

        _zoneManager = serviceProvider.GetRequiredService<IZoneManager>();
        _dbContextFactory = serviceProvider.GetRequiredService<IDbContextFactory<DatabaseContext>>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!GuildPromote.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(GuildPromote));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(GuildPromote), packet);

        if (connection.Player.GuildData is null || connection.Player.GuildData.Guid != packet.GuildId)
            return true;

        var promoterId = GuidHelper.GetPlayerId(connection.Player.Guid);
        var targetId = GuidHelper.GetPlayerId(packet.TargetEntityId);
        var guildId = GuidHelper.GetGuildId(packet.GuildId);

        using var dbContext = _dbContextFactory.CreateDbContext();

        var promoterGuildMember = dbContext.GuildMembers
            .AsNoTracking()
            .SingleOrDefault(x => x.GuildId == guildId && x.Id == promoterId);

        var targetGuildMember = dbContext.GuildMembers
            .Include(x => x.Character)
            .SingleOrDefault(x => x.GuildId == guildId && x.Id == targetId);

        if (promoterGuildMember is null || targetGuildMember is null)
            return true;

        if (targetId == promoterId || !CanPromoteMember(promoterGuildMember.Role, targetGuildMember.Role))
        {
            connection.SendTunneled(new GuildErrorPacket
            {
                MessageName = "GuildPromoteCantPromoteAbove"
            });

            return true;
        }

        if (targetGuildMember.Role == GuildRole.Leader.Id)
        {
            connection.SendTunneled(new GuildErrorPacket
            {
                MessageName = "GuildPromoteAtMaxRank"
            });

            return true;
        }

        var newRole = targetGuildMember.Role - 1;

        if (promoterGuildMember.Role == GuildRole.Officer.Id && newRole < GuildRole.Officer.Id)
        {
            connection.SendTunneled(new GuildErrorPacket
            {
                MessageName = "GuildPromoteCantPromoteAbove"
            });

            return true;
        }

        targetGuildMember.Role = newRole;

        if (dbContext.SaveChanges() <= 0)
            return true;

        var memberName = new NameData
        {
            FirstName = targetGuildMember.Character.FirstName,
            LastName = targetGuildMember.Character.LastName ?? string.Empty
        };

        var online = _zoneManager.TryGetPlayer(packet.TargetEntityId, out var targetPlayer);
        var worldId = 0;
        var profileId = 0;
        var profileRank = 0;

        if (online)
        {
            memberName = targetPlayer!.Name;
            worldId = targetPlayer.Zone.Id;
            profileId = targetPlayer.ActiveProfileId;
            profileRank = targetPlayer.ActiveProfile.Rank;

            if (targetPlayer.GuildData?.Members.TryGetValue(packet.TargetEntityId, out var targetOnlineMember) == true)
                targetOnlineMember.Role = targetGuildMember.Role;
        }

        var guildMemberStatusUpdatePacket = new GuildMemberStatusUpdatePacket
        {
            GuildGuid = packet.GuildId,
            MemberGuid = packet.TargetEntityId,
            Name = memberName,
            Role = targetGuildMember.Role,
            Online = online,
            Type = 4,
            WorldId = worldId,
            ProfileId = profileId,
            ProfileRank = profileRank
        };

        foreach (var member in connection.Player.GuildData.Members.Values)
        {
            if (!_zoneManager.TryGetPlayer(member.Guid, out var guildPlayer))
                continue;

            if (guildPlayer.GuildData is null || guildPlayer.GuildData.Guid != packet.GuildId)
                continue;

            if (guildPlayer.GuildData.Members.TryGetValue(packet.TargetEntityId, out var visibleMember))
                visibleMember.Role = targetGuildMember.Role;

            guildPlayer.SendTunneled(guildMemberStatusUpdatePacket);
        }

        return true;
    }

    private static bool CanPromoteMember(int actorRole, int targetRole)
    {
        if (actorRole == GuildRole.Leader.Id)
            return true;

        if (actorRole == GuildRole.Officer.Id)
            return targetRole > GuildRole.Officer.Id;

        return false;
    }
}
