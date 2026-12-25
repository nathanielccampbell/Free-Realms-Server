using System;
using System.Collections.Generic;
using System.Numerics;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Core.Extensions;
using Sanctuary.Game.Helpers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class ClientPathRequestPacketHandler
{
    private static ILogger _logger = null!;

    private const float RaisedPointHeight = 1f;
    private const int MinRequestIntervalMs = 250;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(ClientPathRequestPacketHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!ClientPathRequest.TryRead(data, out var clientPathRequestPacket))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(ClientPathRequest));
            return false;
        }

        _logger.LogTrace("Received {name} packet. ( {packet} )", nameof(ClientPathRequest), clientPathRequestPacket);

        if (clientPathRequestPacket.EntityId != connection.Player.Guid)
            return true;

        // Evergrove: a real client asks for paths between points in its zone. A point that isn't finite or lies far
        // outside the world never comes from one, and could freeze the Gateway inside the navmesh query
        // (NavMeshPathfinder.TryFindPath now refuses any point off the navmesh), so the request counts as a fault, as a
        // position update with such a point does. A height past Positions.HeightLimit is held at the limit, as in a
        // position update: a player who has fallen through the world may still ask for a path, and gets the usual reply.
        clientPathRequestPacket = clientPathRequestPacket with
        {
            FromPosition = Positions.ClampHeight(clientPathRequestPacket.FromPosition),
            ToPosition = Positions.ClampHeight(clientPathRequestPacket.ToPosition)
        };

        if (!Positions.IsInWorld(clientPathRequestPacket.FromPosition) || !Positions.IsInWorld(clientPathRequestPacket.ToPosition))
        {
            connection.ReportFault();
            return true;
        }

        var clientPathReplyPacket = new ClientPathReplyPacket
        {
            Type = clientPathRequestPacket.RequestType,
            Id = clientPathRequestPacket.RequestId
        };

        // Evergrove: one search every MinRequestIntervalMs. A request sooner (a click-to-move double click, or the
        // client asking again at once after a reply with no path) still gets an answer, the straight line from start to
        // goal: the client waits for a reply to every request, Take Me There for up to 10 s.
        if (Environment.TickCount64 < connection.Player.NextClientPathRequestAt)
        {
            clientPathReplyPacket.Points.Add(clientPathRequestPacket.FromPosition);
            clientPathReplyPacket.Points.Add(clientPathRequestPacket.ToPosition);

            connection.SendTunneled(clientPathReplyPacket);
            return true;
        }

        connection.Player.NextClientPathRequestAt = Environment.TickCount64 + MinRequestIntervalMs;

        var start = clientPathRequestPacket.FromPosition.ToVector3();
        var waypoints = new Queue<Vector3>();

        if (connection.Player.Zone.TryFindClientNavMeshPath(start, clientPathRequestPacket.ToPosition.ToVector3(), waypoints))
        {
            clientPathReplyPacket.Points.Add(Raise(start));

            while (waypoints.Count > 0)
            {
                var waypoint = waypoints.Dequeue();

                clientPathReplyPacket.Points.Add(waypoints.Count == 0 && clientPathReplyPacket.Points.Count == 1
                    ? Raise(waypoint)
                    : new Vector4(waypoint, 1f));
            }
        }
        else if (!connection.Player.Zone.HasNavMesh)
        {
            // Evergrove: the zone's navmesh is fetched at deploy time (tools/deploy/fetch-zone-geometry.sh). Without
            // it, answer as Evergrove did before upstream's navmesh paths: along the roads, start to goal.
            clientPathReplyPacket.Points.Add(clientPathRequestPacket.FromPosition);

            if (connection.Player.Zone.Pathfinder is { } pathfinder)
            {
                foreach (var node in pathfinder.FindPath(start, clientPathRequestPacket.ToPosition.ToVector3()))
                    clientPathReplyPacket.Points.Add(new Vector4(node.Position, 1f));
            }

            clientPathReplyPacket.Points.Add(clientPathRequestPacket.ToPosition);
        }

        connection.SendTunneled(clientPathReplyPacket);

        return true;
    }

    private static Vector4 Raise(Vector3 point) => new(point.X, point.Y + RaisedPointHeight, point.Z, 1f);
}
