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
public static class CheckNamePacketHandler
{
    private static ILogger _logger = null!;
    private static IDbContextFactory<DatabaseContext> _dbContextFactory = null!;
    private static IResourceManager _resourceManager = null!;

    private const ulong NoGuildId = 0;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(CheckNamePacketHandler));

        _dbContextFactory = serviceProvider.GetRequiredService<IDbContextFactory<DatabaseContext>>();
        _resourceManager = serviceProvider.GetRequiredService<IResourceManager>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!NameChangeCheckName.TryRead(data, out var packet))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(NameChangeCheckName));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(NameChangeCheckName), packet);

        var checkNameResponsePacket = new CheckNameResponsePacket();

        checkNameResponsePacket.Type = (NameChangeType)packet.NameType;
        checkNameResponsePacket.Guid = packet.TargetId;

        // TODO: Check if we have the item that let's us change name.
        if (packet.CheckOnly)
        {
            // While the rename cooldown runs, the chat says until when. The client answers AlreadyPendingRequest with
            // its "Rename Pending" window (PaidNameChange.lua NameChangePending), which has no buy button. MissingItem
            // and ServiceUnavailable both open the paid "Buy Name" window instead (seen in game, 2026-10-12).
            if (CharacterRenameCooldown(connection, packet) is TimeSpan cooldown)
            {
                checkNameResponsePacket.Result = CheckNameResponse.AlreadyPendingRequest;
                ChatHelper.SendSystemMessage(connection.Player, RenameCooldown.Message(cooldown));
            }
            else
            {
                checkNameResponsePacket.Result = CheckNameResponse.FoundItem;
            }

            connection.SendTunneled(checkNameResponsePacket);

            return true;
        }

        checkNameResponsePacket.Name = packet.Name.ToNameData();

        checkNameResponsePacket.Result = (NameChangeType)packet.NameType switch
        {
            NameChangeType.Character => OnCheckCharacterName(connection, packet),
            NameChangeType.Guild => OnCheckGuildName(connection, packet),
            _ => CheckNameResponse.Invalid
        };

        connection.SendTunneled(checkNameResponsePacket);

        return true;
    }

    /// <summary>The time left before the player's character may be renamed, or <c>null</c> if it may be now.</summary>
    private static TimeSpan? CharacterRenameCooldown(GatewayConnection connection, NameChangeCheckName packet)
    {
        if ((NameChangeType)packet.NameType != NameChangeType.Character)
            return null;

        using var dbContext = _dbContextFactory.CreateDbContext();

        var characterId = GuidHelper.GetPlayerId(connection.Player.Guid);
        var lastRenamed = dbContext.Characters
            .Where(character => character.Id == characterId)
            .Select(character => character.LastRenamed)
            .FirstOrDefault();

        var remaining = RenameCooldown.Remaining(lastRenamed, DateTimeOffset.UtcNow);
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    private static CheckNameResponse OnCheckCharacterName(GatewayConnection connection, NameChangeCheckName packet)
    {
        // The same rules as at creation (CharacterNameRules).
        switch (CharacterNameRules.Check(packet.Name.FirstName, packet.Name.LastName, _resourceManager.NameFilter))
        {
            case CharacterNameProblem.Invalid:
                return CheckNameResponse.IncorrectLength;
            case CharacterNameProblem.FirstNameTooShort:
                return CheckNameResponse.FirstNameTooShort;
            case CharacterNameProblem.FirstNameTooLong:
                return CheckNameResponse.FirstNameTooLong;
            case CharacterNameProblem.LastNameTooShort:
                return CheckNameResponse.LastNameTooShort;
            case CharacterNameProblem.LastNameTooLong:
                return CheckNameResponse.LastNameTooLong;
            case CharacterNameProblem.IllegalCharacters:
                return CheckNameResponse.IllegalCharacters;
            case CharacterNameProblem.Profane:
                return CheckNameResponse.Profane;
            case CharacterNameProblem.Reserved:
                // a staff or server word: "taken" is the client's message that fits
                return CheckNameResponse.Taken;
        }

        using var dbContext = _dbContextFactory.CreateDbContext();
        var taken = dbContext.Characters.Any(x => x.FirstName == packet.Name.FirstName && x.LastName == packet.Name.LastName);

        if (taken)
            return CheckNameResponse.Taken;

        return CheckNameResponse.Available;
    }

    private static CheckNameResponse OnCheckGuildName(GatewayConnection connection, NameChangeCheckName packet)
    {
        var guildName = GuildHelper.NormalizeName(packet.Name.ToNameData().FullName);

        switch (GuildHelper.ValidateName(guildName))
        {
            case GuildNameValidationResult.IncorrectLength:
                return CheckNameResponse.IncorrectLength;
            case GuildNameValidationResult.IllegalCharacters:
                return CheckNameResponse.IllegalCharacters;
        }

        if (GuildHelper.IsRefused(guildName, _resourceManager.NameFilter))
            return CheckNameResponse.Profane;

        using var dbContext = _dbContextFactory.CreateDbContext();

        var currentGuildGuid = connection.Player.GuildData?.Guid ?? GuidHelper.GetGuildGuid(NoGuildId);

        if (GuildHelper.IsNameTaken(dbContext, currentGuildGuid, guildName))
            return CheckNameResponse.Taken;

        return CheckNameResponse.Available;
    }
}
