using System;
using System.Linq;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Database;
using Sanctuary.Game;
using Sanctuary.Game.Helpers;
using Sanctuary.Gateway.Helpers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;
using Sanctuary.Packet.Common.Attributes;
using Sanctuary.Packet.Common.Chat;
using Sanctuary.Scripting;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class PacketChatHandler
{
    private static ILogger _logger = null!;
    private static ILogger _chatLogger = null!;
    private static IZoneManager _zoneManager = null!;
    private static IDbContextFactory<DatabaseContext> _dbContextFactory = null!;
    private static IChatCommandManager _chatCommandManager = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PacketChatHandler));
        _chatLogger = loggerFactory.CreateLogger("Chat");

        _zoneManager = serviceProvider.GetRequiredService<IZoneManager>();
        _dbContextFactory = serviceProvider.GetRequiredService<IDbContextFactory<DatabaseContext>>();
        _chatCommandManager = serviceProvider.GetRequiredService<IChatCommandManager>();
    }

    private static void SendMuteNotice(GatewayConnection connection)
    {
        DateTimeOffset? mutedUntil = connection.Player.MutedUntil;

        var packet = new PacketChat
        {
            Channel = ChatChannel.System,
            FromName = connection.Player.Name,
            ToName = connection.Player.Name,
            Message = $"You are muted until {mutedUntil:u} and cannot send chat messages."
        };

        connection.Player.SendTunneled(packet);
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!ChatSay.TryRead(data, out var chatSay))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(ChatSay));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(ChatSay), chatSay);

        // What the server passes on to other players.
        var packet = new PacketChat
        {
            Channel = (ChatChannel)chatSay.Channel,
            ToGuid = chatSay.ToEntityId,
            ToName = chatSay.ToName.ToNameData(),
            Message = chatSay.Message,
            Position = chatSay.Position,
            GuildGuid = chatSay.GuildId,
            LanguageId = chatSay.LanguageId,
            AreaNameId = chatSay.AreaNameId ?? 0
        };

        // Only what the real client sends: a chat channel (not System, which would show as a system message), and no
        // more text than its chat box and a character's name take. Then no faster than a person types, commands
        // included (ChatLimits).
        if (!ChatLimits.IsClientChannel(packet.Channel) || !ChatLimits.IsClientSized(packet))
        {
            _logger.LogDebug("Dropped chat on channel {channel}, {length} characters long.", packet.Channel, packet.Message.Length);
            return true;
        }

        if (!ChatLimits.TryUseAllowance(connection.Player))
            return true;

        if (packet.Message.StartsWith(_chatCommandManager.Prefix))
        {
            if (!_chatCommandManager.TryHandle(connection.Player, packet.Message))
            {
                var errorMessage = $"Unknown chat command: {packet.Message}\nTry {_chatCommandManager.Prefix}help";
                ChatHelper.SendSystemMessage(connection.Player, errorMessage);
            }

            return true;
        }

        if (connection.Player.IsMuted())
        {
            SendMuteNotice(connection);
            return true;
        }

        packet.FromGuid = connection.Player.Guid;
        packet.FromName = connection.Player.Name;

        // Only a tell is to someone, and it's delivered only if the name is a player's. On any other channel the name
        // would go to everyone who gets the message just as the client wrote it.
        if (packet.Channel != ChatChannel.Tell)
            packet.ToName = new NameData();

        switch (packet.Channel)
        {
            case ChatChannel.Tell:
                {
                    if (_zoneManager.TryGetPlayer(packet.ToName.FullName, out var toPlayer))
                    {
                        _chatLogger.LogInformation("Tell|From: \"{FromName}\" ({FromGuid}), To: \"{ToName}\" ({ToGuid}), Msg: \"{Message}\"",
                            packet.FromName,
                            packet.FromGuid,
                            packet.ToName,
                            toPlayer.Guid,
                            packet.Message
                        );

                        if (toPlayer.Ignores.Any(x => x.Guid == connection.Player.Guid))
                            break;

                        toPlayer.SendTunneled(packet);

                        var tellEchoPacket = new TellEchoPacket();

                        tellEchoPacket.Name = packet.ToName;
                        tellEchoPacket.Message = packet.Message;

                        connection.Player.SendTunneled(tellEchoPacket);
                    }
                }
                break;

            case ChatChannel.WorldShout:
                {
                    _chatLogger.LogInformation("WorldShout|From: \"{FromName}\" ({FromGuid}), Msg: \"{Message}\"",
                        packet.FromName,
                        packet.FromGuid,
                        packet.Message
                    );

                    // Server-wide, not just the sender's zone: each house is its own zone, so a zone-only shout never
                    // reached a player in a house, and Evergrove's population is small enough for one shared channel.
                    foreach (var onlinePlayer in _zoneManager.Zones.SelectMany(zone => zone.Players))
                    {
                        if (onlinePlayer.Ignores.Any(x => x.Guid == connection.Player.Guid))
                            continue;

                        onlinePlayer.SendTunneled(packet);
                    }
                }
                break;

            case ChatChannel.WorldArea:
                {
                    packet.AreaNameId = connection.Player.ChatAreaNameId;

                    _chatLogger.LogInformation("{Channel}|Area: {AreaNameId}, From: \"{FromName}\" ({FromGuid}), Msg: \"{Message}\"",
                        packet.Channel,
                        packet.AreaNameId,
                        packet.FromName,
                        packet.FromGuid,
                        packet.Message
                    );

                    connection.Player.SendTunneled(packet);

                    if (packet.AreaNameId == 0)
                        break;

                    foreach (var zonePlayer in connection.Player.Zone.Players)
                    {
                        if (zonePlayer.Guid == connection.Player.Guid || zonePlayer.ChatAreaNameId != packet.AreaNameId)
                            continue;

                        if (!zonePlayer.IsChatChannelOn(packet.Channel))
                            continue;

                        if (zonePlayer.Ignores.Any(x => x.Guid == connection.Player.Guid))
                            continue;

                        zonePlayer.SendTunneled(packet);
                    }
                }
                break;

            case ChatChannel.WorldTrade:
            case ChatChannel.WorldLfg:
            case ChatChannel.WorldMembersOnly:
                {
                    _chatLogger.LogInformation("{Channel}|Area: {AreaNameId}, From: \"{FromName}\" ({FromGuid}), Msg: \"{Message}\"",
                        packet.Channel,
                        packet.AreaNameId,
                        packet.FromName,
                        packet.FromGuid,
                        packet.Message
                    );

                    connection.Player.SendTunneled(packet);

                    foreach (var zonePlayer in connection.Player.Zone.Players)
                    {
                        if (zonePlayer.Guid == connection.Player.Guid || !zonePlayer.IsChatChannelOn(packet.Channel))
                            continue;

                        if (zonePlayer.Ignores.Any(x => x.Guid == connection.Player.Guid))
                            continue;

                        zonePlayer.SendTunneled(packet);
                    }
                }
                break;

            case ChatChannel.GuildSay:
                {
                    if (connection.Player.GuildData is null)
                        break;

                    packet.GuildGuid = connection.Player.GuildData.Guid;

                    _chatLogger.LogInformation("GuildSay|GuildGuid: {GuildGuid}, From: \"{FromName}\" ({FromGuid}), Msg: \"{Message}\"",
                        packet.GuildGuid,
                        packet.FromName,
                        packet.FromGuid,
                        packet.Message
                    );

                    foreach (var member in connection.Player.GuildData.Members.Values)
                    {
                        if (!_zoneManager.TryGetPlayer(member.Guid, out var guildPlayer))
                            continue;

                        if (guildPlayer.Guid != connection.Player.Guid && guildPlayer.Ignores.Any(x => x.Guid == connection.Player.Guid))
                            continue;

                        guildPlayer.SendTunneled(packet);
                    }
                }
                break;

            default:
                {
                    _chatLogger.LogInformation("{Channel}|From: \"{FromName}\" ({FromGuid}), Msg: \"{Message}\"",
                        packet.Channel,
                        packet.FromName,
                        packet.FromGuid,
                        packet.Message
                    );

                    connection.Player.SendTunneled(packet);

                    foreach (var visiblePlayer in connection.Player.VisiblePlayers)
                    {
                        if (visiblePlayer.Value.Ignores.Any(x => x.Guid == connection.Player.Guid))
                            continue;

                        visiblePlayer.Value.SendTunneled(packet);
                    }
                }
                break;
        }

        return true;
    }
}