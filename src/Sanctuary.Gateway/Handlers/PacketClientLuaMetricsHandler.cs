using System;
using System.Linq;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Core.Helpers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

/// <summary>
/// Opcode 142, the client's Lua UI metrics. The client expects no reply, so the counters are only logged, apart from
/// the "TakeMeThere" one, which is passed on to <see cref="TakeMeThereRequestPacketHandler"/>.
/// </summary>
[PacketHandler]
public static class PacketClientLuaMetricsHandler
{
    private static ILogger _logger = null!;

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        _logger = loggerFactory.CreateLogger(nameof(PacketClientLuaMetricsHandler));
    }

    public static bool HandlePacket(GatewayConnection connection, Span<byte> data)
    {
        // Telemetry only (Evergrove, task 27): the client expects no reply, and an event we can't read is not worth
        // more than a debug line, nor a dropped connection.
        if (!ScriptCounters.TryRead(data, out var packet))
        {
            _logger.LogDebug("Unreadable {packet}. ( {data} )", nameof(ScriptCounters), PacketLog.Hex(data));
            return true;
        }

        foreach (var counter in packet.Counters)
            _logger.LogTrace("{connection} sent client Lua metric {name} = {value}.", connection, counter.CounterName, counter.CounterValue);

        if (TakeMeThereRequestPacket.TryFrom([.. packet.Counters.Select(counter => (counter.CounterName, counter.CounterValue))], out var takeMeThere))
            return TakeMeThereRequestPacketHandler.HandlePacket(connection, takeMeThere);

        return true;
    }
}
