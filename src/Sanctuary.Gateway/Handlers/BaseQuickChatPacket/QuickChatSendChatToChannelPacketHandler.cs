using System;
using System.Linq;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Game;
using Sanctuary.Game.Helpers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;
using Sanctuary.Packet.Common.Chat;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class QuickChatSendChatToChannelPacketHandler
{
    private static ILogger _logger = null!;
    private static IZoneManager _zoneManager = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(QuickChatSendChatToChannelPacketHandler));
        _zoneManager = serviceProvider.GetRequiredService<IZoneManager>();
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!QuickChatSendChatToChannel.TryRead(data, out var request))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(QuickChatSendChatToChannel));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(QuickChatSendChatToChannel), request);

        // What the server passes on to other players.
        var packet = new QuickChatSendChatToChannelPacket
        {
            Id = request.PhraseId,
            Channel = (ChatChannel)request.Channel,
            AreaNameId = request.AreaNameId,
            GuildGuid = request.GuildId
        };

        if (!ChatLimits.IsClientChannel(packet.Channel) || connection.Player.IsMuted()
            || !ChatLimits.TryUseAllowance(connection.Player))
            return true;

        packet.Guid = connection.Player.Guid;
        packet.Name = connection.Player.Name;

        switch (packet.Channel)
        {
            case ChatChannel.GuildSay:
                {
                    if (connection.Player.GuildData is null)
                        break;

                    packet.GuildGuid = connection.Player.GuildData.Guid;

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

            case ChatChannel.WorldArea:
                {
                    packet.AreaNameId = connection.Player.ChatAreaNameId;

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

            // Server-wide, as typed shouts are (PacketChatHandler).
            case ChatChannel.WorldShout:
                {
                    foreach (var onlinePlayer in _zoneManager.Zones.SelectMany(zone => zone.Players))
                    {
                        if (onlinePlayer.Ignores.Any(x => x.Guid == connection.Player.Guid))
                            continue;

                        onlinePlayer.SendTunneled(packet);
                    }
                }
                break;

            // Say, and anything unexpected: the sender and the players near them, as typed chat does.
            default:
                {
                    if (packet.Channel != ChatChannel.WorldSay)
                        _logger.LogWarning("Unhandled chat channel {channel}.", packet.Channel);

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