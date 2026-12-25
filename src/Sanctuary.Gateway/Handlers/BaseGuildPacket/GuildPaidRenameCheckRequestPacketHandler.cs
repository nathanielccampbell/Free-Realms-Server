using System;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Core.Helpers;
using Sanctuary.Database;
using Sanctuary.Gateway.Helpers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class GuildPaidRenameCheckRequestPacketHandler
{
    private static ILogger _logger = null!;
    private static IDbContextFactory<DatabaseContext> _dbContextFactory = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(GuildPaidRenameCheckRequestPacketHandler));

        _dbContextFactory = serviceProvider.GetRequiredService<IDbContextFactory<DatabaseContext>>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!GuildPaidRenameCheckRequest.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(GuildPaidRenameCheckRequest));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(GuildPaidRenameCheckRequest), packet);

        var guildName = GuildHelper.NormalizeName(packet.NewName);
        var guildGuid = ResolveGuildGuid(connection, packet.GuildId);
        var result = 5;
        int? role = null;

        if (!GuildHelper.IsValidName(guildName))
        {
            result = 2;
        }
        else if (!GuidHelper.IsGuildGuid(guildGuid))
        {
            // Evergrove: not a guild GUID (only a modified client sends one while in no guild), so not a guild leader;
            // the lookups below would throw on it.
            result = 1;
        }
        else
        {
            using var dbContext = _dbContextFactory.CreateDbContext();

            role = GuildHelper.GetMemberRole(dbContext, guildGuid, connection.Player.Guid);

            if (!GuildHelper.IsLeaderRole(role))
            {
                result = 1;
            }
            else if (GuildHelper.IsNameTaken(dbContext, guildGuid, guildName))
            {
                result = 3;
            }
        }

        var guildPaidRenameCheckReplyPacket = new GuildPaidRenameCheckReplyPacket
        {
            Guid = guildGuid,
            Name = guildName,
            Result = result
        };

        _logger.LogTrace(
            "Guild paid rename check result. PacketGuildGuid: {packetGuildGuid}, GuildGuid: {guildGuid}, CharacterId: {characterId}, Role: {role}, Name: \"{name}\", Result: {result}",
            packet.GuildId,
            guildGuid,
            GuidHelper.GetPlayerId(connection.Player.Guid),
            role,
            guildName,
            result);

        connection.SendTunneled(guildPaidRenameCheckReplyPacket);

        return true;
    }

    private static ulong ResolveGuildGuid(GatewayConnection connection, ulong packetGuildGuid)
    {
        if (connection.Player.GuildData is not null)
            return connection.Player.GuildData.Guid;

        return packetGuildGuid;
    }
}
