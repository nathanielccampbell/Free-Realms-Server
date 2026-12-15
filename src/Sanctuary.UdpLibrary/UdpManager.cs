using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Collections.Pooled;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Sanctuary.Core.IO;
using Sanctuary.UdpLibrary.Abstractions;
using Sanctuary.UdpLibrary.Configuration;
using Sanctuary.UdpLibrary.Enumerations;
using Sanctuary.UdpLibrary.Internal;
using Sanctuary.UdpLibrary.Packets;
using Sanctuary.UdpLibrary.Statistics;

namespace Sanctuary.UdpLibrary;

/// <summary>
/// The purpose of the UdpManager is to manage a set of connections that are coming in on a particular port.
/// Typically an application will only have one UdpManager taking care of all incoming connections.  The
/// exception is if the application is talking to two distinct sets of individuals.  For example, the leaf
/// server application might have a UdpManager to manage the connections to all the users/players who will
/// be connecting.  It may then have a second UdpManager to manage its connection to a master server
/// someplace (though in theory it could use one UdpManager for everything).
///
/// The UdpManager owns the solitary socket that all data being sent/received by any of the managed connections uses.
/// When the UdpManager is created, it is given a port-number that it uses for this purpose.  The UdpManager is capable
/// of establishing new connections to other UdpManager, or it is also capable of accepting new connections.
/// </summary>
public class UdpManager<TConnection> : IUdpManager, IDisposable where TConnection : UdpConnection
{
    private readonly Lock _clockGuard = new();
    // private readonly Lock _poolGuard = new();
    private readonly Lock _eventListGuard = new();
    private readonly Lock _availableEventGuard = new();
    private readonly Lock _statsGuard = new();
    private readonly Lock _disconnectPendingGuard = new();
    // private readonly Lock _simulateGuard = new();
    private readonly Lock _giveTimeGuard = new();
    private readonly Lock _connectionGuard = new();
    private readonly Lock _handlerGuard = new();

    public UdpClockStamp CachedClock { get; private set; }

    private UdpClockStamp LastReceiveTime;
    private UdpClockStamp LastSendTime;

    public UdpParams Params { get; set; }

    public readonly IServiceProvider _serviceProvider;

    /// <summary>
    /// The application's logger for this manager (category: the manager's type), or a null logger if the service
    /// provider has no <see cref="ILoggerFactory"/>.
    /// </summary>
    public ILogger Logger { get; }

    private readonly ConnectLimiter _connectLimiter;

    private readonly Lock _replyGuard = new();
    private readonly ReplyLimiter _replyLimiter;

    private readonly IUdpDriver _driver;

    private readonly List<UdpConnection> _dueConnections = [];

    protected UdpClockStamp LastEmptySocketBufferStamp;

    // how long the currently being processed packet could have possibly been sitting in the socket-buffer waiting for processing (which is effectively how long it has been since we last quit polling packets from the socket queue)
    public UdpClockStamp ProcessingInducedLag { get; private set; }

    protected ErrorCondition ErrorCondition;

    /// <summary>False when the listening socket could not be bound (e.g. port in use).</summary>
    public bool IsSocketBound => ErrorCondition != ErrorCondition.CouldNotBindSocket;

    protected readonly PooledList<TConnection> ConnectionList;
    protected readonly PooledList<UdpConnection> DisconnectPendingList;

    // Keyed by the whole address, which compares by its bytes: a key that was only its hash code let two addresses that
    // hash alike share an entry, and removing one connection could then take out the other's (Evergrove).
    // Each key is the connection's own copy (UdpConnection.SocketAddress), never the receive buffer.
    protected readonly ConcurrentDictionary<SocketAddress, TConnection> AddressHashTable;
    protected readonly ConcurrentDictionary<int, TConnection> ConnectCodeHashTable;

    private readonly Internal.PriorityQueue<UdpConnection, UdpClockStamp>? PriorityQueue;

    private UdpClockStamp MinimumScheduledStamp;

    private int RandomSeed;

    // TODO Pooling
    // private PooledQueue<PooledLogicalPacket> PoolCreatedList = new();
    // private PooledQueue<PooledLogicalPacket> PoolAvailableList = new();

    private int EventListBytes;
    private LinkedList<CallbackEvent> EventList = new();
    private LinkedList<CallbackEvent> AvailableEventList = new();

    private byte[] _buffer;
    private SocketAddress _socketAddress;

    /// <summary>
    /// The shortest connect request a connection can be made from: the 2-byte header, the protocol version, the connect
    /// code and the largest packet size. UdpConnection's Connect case reads all three and sends no confirm without them,
    /// so a shorter request would only hold a connection slot until HandshakeTimeout.
    /// </summary>
    internal const int MinConnectRequestLength = 2 + 4 + 4 + 4;

    public bool EventQueuing
    {
        // don't allow changing of queuing mode while inside GiveTime from another thread

        get
        {
            lock (_giveTimeGuard)
            {
                return Params.EventQueuing;
            }
        }
        set
        {
            lock (_giveTimeGuard)
            {
                Params.EventQueuing = value;
            }
        }
    }

    UdpManagerStatistics ManagerStats;
    UdpClockStamp ManagerStatsResetTime;

    public UdpManager(UdpParams udpParams, IServiceProvider serviceProvider)
    {
        // negative ClockSyncDelay is not allowed (makes no sense)
        ArgumentOutOfRangeException.ThrowIfNegative(udpParams.ClockSyncDelay);

        // crc bytes must be between 0 and 4
        ArgumentOutOfRangeException.ThrowIfNegative(udpParams.CrcBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(udpParams.CrcBytes, 4);

        // illegal encryption method specified
        for (var i = 0; i < Constants.EncryptPasses; i++)
        {
            ArgumentOutOfRangeException.ThrowIfNegative((byte)udpParams.EncryptMethod[i]);
            ArgumentOutOfRangeException.ThrowIfGreaterThan((byte)udpParams.EncryptMethod[i], 4);
        }

        // a hash table size greater than zero is required
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(udpParams.HashTableSize, 0);

        // raw packet size must be at least 64 bytes
        ArgumentOutOfRangeException.ThrowIfLessThan(udpParams.MaxRawPacketSize, 64);

        // the least a connect request may ask for can't be more than we use ourselves, or every request would be ignored
        ArgumentOutOfRangeException.ThrowIfNegative(udpParams.MinRawPacketSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(udpParams.MinRawPacketSize, Math.Min(udpParams.MaxRawPacketSize, Constants.HardMaxRawPacketSize));

        // incoming socket buffer size must be at least as big as one raw packet
        ArgumentOutOfRangeException.ThrowIfLessThan(udpParams.IncomingBufferSize, udpParams.MaxRawPacketSize);

        // keep alive delay can't be negative
        ArgumentOutOfRangeException.ThrowIfNegative(udpParams.KeepAliveDelay);

        // port alive delay can't be negative
        ArgumentOutOfRangeException.ThrowIfNegative(udpParams.PortAliveDelay);

        // must have at least 1 connection allowed
        ArgumentOutOfRangeException.ThrowIfLessThan(udpParams.MaxConnections, 1);

        // outgoing socket buffer must larger than a raw packet size
        ArgumentOutOfRangeException.ThrowIfLessThan(udpParams.OutgoingBufferSize, udpParams.MaxRawPacketSize);

        // packet history must be at least 1
        ArgumentOutOfRangeException.ThrowIfLessThan(udpParams.PacketHistoryMax, 1);

        // port cannot be negative
        ArgumentOutOfRangeException.ThrowIfNegative(udpParams.Port);

        // if encryption expansion is larger than raw packet size, we are screwed
        ArgumentOutOfRangeException.ThrowIfGreaterThan(udpParams.UserSuppliedEncryptExpansionBytes + udpParams.UserSuppliedEncryptExpansionBytes2, udpParams.MaxRawPacketSize);

        for (var i = 0; i < Constants.ReliableChannelCount; i++)
            ArgumentOutOfRangeException.ThrowIfLessThan(udpParams.Reliable[i].MaxOutstandingBytes, udpParams.MaxRawPacketSize);

        if (udpParams.Port == 0 && udpParams.PortRange != 0)
            throw new ArgumentOutOfRangeException("port range requires a valid port");

        Params = udpParams;

        _serviceProvider = serviceProvider;

        Logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger(GetType().FullName ?? GetType().Name) ?? NullLogger.Instance;

        _connectLimiter = new ConnectLimiter(Params);
        _replyLimiter = new ReplyLimiter(Params);

        Params.MaxRawPacketSize = Math.Min(Params.MaxRawPacketSize, Constants.HardMaxRawPacketSize);

        if (Params.MaxDataHoldSize == -1)
            Params.MaxDataHoldSize = Params.MaxRawPacketSize;

        if (Params.PooledPacketSize == -1)
            Params.PooledPacketSize = Params.MaxRawPacketSize;

        Params.MaxDataHoldSize = Math.Min(Params.MaxDataHoldSize, Params.MaxRawPacketSize);

        // the starting queue limits (see UdpConnection.RaiseStartingLimits): 0 is off, less makes no sense, and a
        // memory limit that can't hold even one packet would have every connection dropped at its first
        ArgumentOutOfRangeException.ThrowIfNegative(Params.StartingMaxQueuedPacketsPerConnection);
        ArgumentOutOfRangeException.ThrowIfNegative(Params.StartingMaxQueuedBytesPerConnection);
        ArgumentOutOfRangeException.ThrowIfNegative(Params.StartingReliableWindow);
        ArgumentOutOfRangeException.ThrowIfNegative(Params.StartingReliableOverflowBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(Params.StartingTimeout);

        // room for the few small answers a connection gets before the application knows it, or the first would end it
        if (Params.StartingReliableOverflowBytes > 0)
            ArgumentOutOfRangeException.ThrowIfLessThan(Params.StartingReliableOverflowBytes, 4 * Params.MaxRawPacketSize);

        // a time too short to log in within would end every connection, and one inside the handshake's own would only
        // count the connections that has already given up on
        if (Params.StartingTimeout > 0)
            ArgumentOutOfRangeException.ThrowIfLessThan(Params.StartingTimeout, Math.Max(1000, Params.HandshakeTimeout));

        if (Params.StartingMaxQueuedBytesPerConnection > 0)
            ArgumentOutOfRangeException.ThrowIfLessThan(Params.StartingMaxQueuedBytesPerConnection, QueuedPacketCost(0));

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            _driver = udpParams.UdpDriver ?? new UdpDriverWindows();
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            _driver = udpParams.UdpDriver ?? new UdpDriverLinux();
        }

        ArgumentNullException.ThrowIfNull(_driver);

        Clock();

        RandomSeed = (int)CachedClock;

        LastReceiveTime = 0;
        LastSendTime = 0;
        LastEmptySocketBufferStamp = 0;
        ProcessingInducedLag = 0;
        MinimumScheduledStamp = 0;
        EventListBytes = 0;

        if (!udpParams.AvoidPriorityQueue)
            PriorityQueue = new Internal.PriorityQueue<UdpConnection, UdpClockStamp>(Params.MaxConnections);

        ConnectionList = new PooledList<TConnection>();
        DisconnectPendingList = new PooledList<UdpConnection>();

        AddressHashTable = new ConcurrentDictionary<SocketAddress, TConnection>(Environment.ProcessorCount, Params.HashTableSize);

        // rarely used, so make it a fraction of the main tables size
        ConnectCodeHashTable = new ConcurrentDictionary<int, TConnection>(Environment.ProcessorCount, Math.Max(Params.HashTableSize / 5, 10));

        if (Params.PortRange == 0)
        {
            CreateAndBindSocket(Params.Port);
        }
        else
        {
            var r = Random() % Params.PortRange;

            for (var i = 0; i < Params.PortRange; i++)
            {
                CreateAndBindSocket(Params.Port + ((r + i) % Params.PortRange));

                if (ErrorCondition != ErrorCondition.CouldNotBindSocket)
                    break;
            }
        }

        _socketAddress = new SocketAddress(AddressFamily.InterNetwork);
        _buffer = GC.AllocateArray<byte>(Params.MaxRawPacketSize, true);

        WarnIfSocketBuffersCapped();
    }

    /// <summary>
    /// Linux silently caps socket buffers at net.core.rmem_max and wmem_max, and a receive buffer smaller than asked for
    /// is the first thing to break under load (see docs/performance/baseline.md), so say so at startup.
    /// </summary>
    private void WarnIfSocketBuffersCapped()
    {
        if (Params.UdpDriver is not null || !OperatingSystem.IsLinux())
            return;

        WarnIfCapped("net.core.rmem_max", "receive", Params.IncomingBufferSize);
        WarnIfCapped("net.core.wmem_max", "send", Params.OutgoingBufferSize);
    }

    private void WarnIfCapped(string setting, string direction, int wanted)
    {
        try
        {
            var path = "/proc/sys/" + setting.Replace('.', '/');

            if (!int.TryParse(System.IO.File.ReadAllText(path).Trim(), out var limit) || limit >= wanted)
                return;

            Logger.LogWarning("The {direction} buffer for UDP port {port} is capped at {limit} KiB by {setting}, below the {wanted} KiB asked for. Raise it: sudo sysctl -w {setting}={wantedBytes} (and add it to /etc/sysctl.conf).",
                direction, Params.Port, limit / 1024, setting, wanted / 1024, setting, wanted);
        }
        catch (Exception)
        {
            // not readable (a container, say): nothing to report
        }
    }

    protected void CloseSocket()
    {
        _driver.SocketClose();
    }

    protected void CreateAndBindSocket(int usePort)
    {
        CloseSocket();

        ErrorCondition = ErrorCondition.None;

        if (!_driver.SocketOpen(usePort, Params.IncomingBufferSize, Params.OutgoingBufferSize, Params.BindIpAddress))
            ErrorCondition = ErrorCondition.CouldNotBindSocket;
    }

    private UdpClockStamp Clock()
    {
        lock (_clockGuard)
        {
            return CachedClock = _driver.Clock();
        }
    }

    private UdpClockStamp ClockElapsed(UdpClockStamp stamp)
    {
        return UdpMisc.ClockDiff(stamp, Clock());
    }

    public uint LocalSyncStampLong()
    {
        return (uint)Clock();
    }

    public ushort LocalSyncStampShort()
    {
        return (ushort)Clock();
    }

    public UdpClockStamp CachedClockElapsed(UdpClockStamp start)
    {
        return UdpMisc.ClockDiff(start, CachedClock);
    }

    // the longest one GiveTime delivers queued events for, before the connections get their time
    private const int MaxDeliveryTime = 100;

    public bool GiveTime(int maxPollingTime = 500, bool giveConnectionsTime = true)
    {
        lock (_giveTimeGuard)
        {
            Clock();

            lock (_statsGuard)
            {
                ManagerStats.Iterations++;
            }

            var found = false;

            if (maxPollingTime != 0)
            {
                var start = CachedClock;

                while (true)
                {
                    var curStamp = CachedClock;

                    // TODO: Packet History

                    // TODO: Simulation

                    var res = _driver.SocketReceive(_buffer, _socketAddress);

                    if (res < 0)
                    {
                        LastEmptySocketBufferStamp = CachedClock;
                        break;
                    }

                    lock (_statsGuard)
                    {
                        LastReceiveTime = curStamp;
                        ManagerStats.BytesReceived += res;
                        ManagerStats.PacketsReceived++;
                    }

                    var data = _buffer.AsSpan(0, res);

                    // if the application takes too long to process packets, or doesn't give the UdpManager frequent enough time via GiveTime
                    // then it's possible that we will have a clock-sync packet that is sitting in the socket buffer waiting to be processed
                    // we don't want the applications inability to give us frequent processing time to totally whack up the clock sync stuff
                    // so we have the clock-sync code ignore clock-sync packets that get stalled in the socket buffer for too long because our
                    // application is busy processing other packets that were queued before it, or because the application paused for a long
                    // time before calling GiveTime.
                    // note: this is intended to prevent cpu induced stalls from causing a sync packet to appear to take longer.  For example
                    // if the player is on a modem, it's possible for the socket-buffer to fill up while the application is stalled and cause the
                    // the sync-packet to actually get stalled at the terminal buffer on the other end up of the modem.  When the application starts
                    // processing again, it will empty the socket-buffer, but then the get an empty-socket-buffer briefly until the terminal server
                    // can send the rest of the buffered packets on over.  A large client side receive socket buffer may help in this regard.
                    ProcessingInducedLag = CachedClockElapsed(LastEmptySocketBufferStamp);

                    found = true;

                    ProcessRawPacketGuarded(_socketAddress, data);

                    if (ClockElapsed(start) >= maxPollingTime)
                    {
                        lock (_statsGuard)
                        {
                            ManagerStats.MaxPollingTimeExceeded++;
                        }

                        break;
                    }
                }
            }

            if (Params.EventQueuing && EventList.Count > 0)
            {
                // Deliver application callbacks outside ProcessRawPacket/GiveTime's connection locks. For a slice of time,
                // then on to the connections: returning here instead left the socket unread and every connection without
                // its acks, resends and timeouts until a whole backlog was delivered, so one client's burst stalled everyone.
                DeliverEvents(Math.Min(maxPollingTime, MaxDeliveryTime));
                found = true;
            }

            if (giveConnectionsTime)
            {
                if (PriorityQueue is not null)
                {
                    // give time to everybody in the priority-queue that needs it
                    var curPriority = CachedClock;

                    // at the time we start processing the priority queue, we should effectively be taking a snap-shot
                    // of everybody who needs time, before we give anybody time.  Otherwise, it is possible that in the
                    // process of giving one connection time, another connection could get bumped up the queue to the point
                    // where it needs time now as well (for example, one connection sending another connection data during the
                    // give time phase).  Although very rare, in theory this could result in an infinite loop situation.
                    // To solve this, we simply set the earliest time period that somebody can schedule for to 1 ms after
                    // the current time stamp that we are processing, effectively making it impossible for any connection
                    // to be given time twice in the same interation of the loop below

                    lock (_connectionGuard)
                    {
                        MinimumScheduledStamp = curPriority + 1;
                    }

                    var processed = 0;

                    while (true)
                    {
                        UdpConnection? top;

                        lock (_connectionGuard)
                        {
                            top = PriorityQueue.TopRemove(curPriority);
                        }

                        if (top is null)
                            break;

                        if (Params.ParallelConnectionGiveTime)
                            _dueConnections.Add(top);
                        else
                            GiveConnectionTimeGuarded(top);

                        processed++;
                    }

                    if (_dueConnections.Count > 0)
                    {
                        // Evergrove's fault isolation (F4) holds in parallel too: one connection's exception drops it alone.
                        Parallel.ForEach(_dueConnections, GiveConnectionTimeGuarded);
                        _dueConnections.Clear();
                    }

                    lock (_statsGuard)
                    {
                        ManagerStats.PriorityQueueProcessed += processed;
                        ManagerStats.PriorityQueuePossible += ConnectionList.Count;
                    }
                }
                else
                {
                    // a snapshot, since a connection that disconnects during its time removes itself from the list
                    foreach (var con in ConnectionList.ToArray())
                    {
                        GiveConnectionTimeGuarded(con);
                    }
                }

                ProcessDisconnectPending();
            }

            // TODO Simulation

            return found;
        }
    }

    private void DeliverEvents(int maxProcessingTime)
    {
        var start = Clock();

        while (true)
        {
            var ce = EventListPop();

            if (ce is null)
                break;

            DeliverEventGuarded(ce);

            if (ClockElapsed(start) >= maxProcessingTime)
            {
                lock (_statsGuard)
                {
                    ManagerStats.MaxDeliveryTimeExceeded++;
                }

                break;
            }
        }
    }

    /// <summary>
    /// Delivers one queued event. As for a packet whose callbacks run inline (<see cref="ProcessRawPacketGuarded"/>), an
    /// exception from the application's callback must never reach the caller of <see cref="GiveTime"/>: the connection it
    /// belongs to is dropped instead, and the events after it are still delivered.
    /// </summary>
    private void DeliverEventGuarded(CallbackEvent ce)
    {
        try
        {
            DeliverEvent(ce);
        }
        catch (Exception ex)
        {
            if (ce.Source is null)
            {
                Logger.LogError(ex, "An exception escaped while delivering a queued {event} event.", ce.EventType);
                return;
            }

            var activity = $"delivering a queued {ce.EventType} event";

            if (ce.Payload is not null)
            {
                var data = ce.Payload.GetDataPtr().Slice(0, ce.Payload.GetDataLen());

                activity += $" (a {data.Length} byte packet: {Convert.ToHexString(data.Slice(0, Math.Min(data.Length, 32)))}{(data.Length > 32 ? "..." : "")})";
            }

            DropFaultedConnection(ce.Source, ce.Source.SocketAddress, ex, activity);
        }
    }

    private void DeliverEvent(CallbackEvent ce)
    {
        switch (ce.EventType)
        {
            case CallbackEventType.RoutePacket:
                {
                    if (ce.Source is null)
                        break;

                    Interlocked.Decrement(ref ce.Source.QueuedPackets);
                    Interlocked.Add(ref ce.Source.QueuedBytes, -QueuedPacketCost(ce.Payload?.GetDataLen() ?? 0));

                    // Inline, a packet is routed only while its connection is connected (UdpConnection.CallbackRoutePacket).
                    // Queued, the connection may have gone since: a refused login or a kick in the packet before this one,
                    // a fault limit. Its handlers must not run for a connection that is no longer there.
                    if (ce.Payload is null || ce.Source.Status != Status.Connected)
                        break;

                    ce.Source.OnRoutePacket(ce.Payload.GetDataPtr().Slice(0, ce.Payload.GetDataLen()));
                }
                break;

            case CallbackEventType.ConnectComplete:
                {
                    ce.Source?.OnConnectComplete();
                }
                break;

            case CallbackEventType.Terminated:
                {
                    ce.Source?.OnTerminated();
                }
                break;

            case CallbackEventType.CrcReject:
                {
                    if (ce.Source is null)
                        break;

                    Interlocked.Decrement(ref ce.Source.QueuedCrcRejects);

                    // as for a packet: nothing for a connection that is no longer there
                    if (ce.Payload is null || ce.Source.Status != Status.Connected)
                        break;

                    var data = ce.Payload.GetDataPtr();

                    ce.Source.OnCrcReject(data.Slice(0, ce.Payload.GetDataLen()));
                }
                break;

            case CallbackEventType.PacketCorrupt:
                {
                    // Delivered although its connection has been disconnected since, because it says why: it is queued by
                    // UdpConnection.CallbackCorruptPacket, which disconnects the connection straight after.
                    if (ce.Payload is null)
                        break;

                    var data = ce.Payload.GetDataPtr();

                    ce.Source?.OnPacketCorrupt(data.Slice(0, ce.Payload.GetDataLen()), ce.Reason);
                }
                break;

            case CallbackEventType.ConnectRequest:
                {
                    if (ce.Source is null)
                        break;

                    if (!OnConnectRequest(ce.Source))
                        ce.Source.InternalDisconnect(0, DisconnectReason.ConnectionRefused);

                }
                break;

            default:
                break;
        }
    }

    /// <summary>
    /// Processes one incoming packet. An exception from it (in this library or in the application's callbacks) must never
    /// reach the caller of <see cref="GiveTime"/>, because that is the server's only loop: the connection the packet
    /// belongs to is dropped instead.
    /// </summary>
    private void ProcessRawPacketGuarded(SocketAddress socketAddress, Span<byte> data)
    {
        try
        {
            ProcessRawPacket(socketAddress, data);
        }
        catch (Exception ex)
        {
            DropFaultedConnection(AddressGetConnection(socketAddress), socketAddress, ex, $"processing a {data.Length} byte packet ({Convert.ToHexString(data.Slice(0, Math.Min(data.Length, 32)))}{(data.Length > 32 ? "..." : "")})");
        }
    }

    private void GiveConnectionTimeGuarded(UdpConnection con)
    {
        try
        {
            con.GiveTime();
        }
        catch (Exception ex)
        {
            DropFaultedConnection(con, con.SocketAddress, ex, "giving it processing time");
        }
    }

    private void DropFaultedConnection(UdpConnection? con, SocketAddress socketAddress, Exception exception, string activity)
    {
        lock (_statsGuard)
        {
            ManagerStats.ConnectionFaults++;
        }

        if (con is null)
        {
            Logger.LogError(exception, "An exception escaped while {activity} from {address}, which has no connection.", activity, FormatAddress(socketAddress));
            return;
        }

        if (con.Status == Status.Disconnected)
        {
            // it already disconnected (the exception came from the application's disconnect callback), so there is nothing to drop
            Logger.LogError(exception, "An exception escaped while {activity} for {connection}, which had already disconnected.", activity, con);
            return;
        }

        Logger.LogError(exception, "Dropping {connection}: an exception escaped while {activity}.", con, activity);

        try
        {
            con.InternalDisconnect(0, DisconnectReason.CorruptPacket);
        }
        catch (Exception disconnectException)
        {
            // the connection is removed before the application hears of the disconnect, so this can only be the application's callback
            Logger.LogError(disconnectException, "{connection} also threw while disconnecting.", con);

            RemoveConnection(con);
        }
    }

    private static string FormatAddress(SocketAddress socketAddress)
    {
        try
        {
            return new IPEndPoint(IPAddress.Any, 0).Create(socketAddress).ToString() ?? "an unknown address";
        }
        catch
        {
            return "an unknown address";
        }
    }

    private void ProcessDisconnectPending()
    {
        lock (_disconnectPendingGuard)
        {
            DisconnectPendingList.RemoveAll(x => x.Status == Status.Disconnected);
        }
    }

    protected void ProcessRawPacket(SocketAddress socketAddress, Span<byte> data)
    {
        var reader = new PacketReader(data);

        if (!reader.TryRead(out byte zeroByte))
            return;

        if (!reader.TryRead(out byte packetType))
            return;

        if (data.Length == 2 && zeroByte == 0 && packetType == (byte)UdpPacketType.PortAlive)
            return;

        // any length: a requester pads its request to the size of the reply it wants (see TryAdmitUnverifiedReply)
        if (zeroByte == 0 && packetType == (byte)UdpPacketType.ServerStatus)
        {
            SendServerStatus(socketAddress, data.Length);
            return;
        }

        var con = AddressGetConnection(socketAddress);

        if (con == null)
        {
            if (data.Length == 0)
                return;

            if (data.Length >= 6 && zeroByte == 0 && packetType == (byte)UdpPacketType.Unknown)
                return;

            if (zeroByte == 0 && packetType == (byte)UdpPacketType.Connect)
            {
                // A request too short to hold the protocol version, connect code and packet size can't become a connection, so it
                // is dropped before it is counted against the sender's connect allowance (a burst of them would
                // otherwise refuse the sender's next real request).
                if (data.Length < MinConnectRequestLength)
                    return;

                // Checked before the limits below, so a request that is ignored for its size uses up none of them and makes
                // no connection.
                if (Params.MinRawPacketSize > 0)
                {
                    var askedSize = BinaryPrimitives.ReadInt32BigEndian(data.Slice(ConnectRequestSizeOffset));

                    if (askedSize < Params.MinRawPacketSize)
                    {
                        CountRefusal(ConnectRefusal.PacketSize);
                        LogRefusal(socketAddress, ConnectRefusal.PacketSize, askedSize);
                        return;
                    }
                }

                ConnectRefusal refusal;

                lock (_connectionGuard)
                {
                    refusal = ConnectionList.Count >= Params.MaxConnections
                        ? ConnectRefusal.ServerFull
                        : _connectLimiter.TryAdmit(socketAddress, CachedClock);
                }

                if (refusal != ConnectRefusal.None)
                {
                    CountRefusal(refusal);
                    LogRefusal(socketAddress, refusal);
                    return;
                }

                // Skip protocol version. A request too short to hold it and the connect code is dropped quietly: Advance
                // threw on it, and each one was logged as an exception (Evergrove).
                if (!reader.TryReadInt32(out _) || !reader.TryReadInt32(out int connectCode))
                    return;

                var newCon = ActivatorUtilities.CreateInstance<TConnection>(_serviceProvider, this, socketAddress, connectCode);

                if (newCon is not null)
                {
                    AddConnection(newCon);

                    newCon.GiveTime();
                    newCon.ProcessRawPacket(data);

                    CallbackConnectRequest(newCon);
                }
            }
            else
            {
                if (Params.AllowPortRemapping)
                {
                    if (zeroByte == 0 && packetType == (byte)UdpPacketType.RequestRemap)
                    {
                        // ok, we got a packet from somebody, that we don't know who they are, but, it appears they are asking
                        // for their address/port to be remapped.  If we allow port (and/or address) remapping, then go ahead
                        // an honor their request if possible

                        if (!reader.TryReadInt32(out int connectCode))
                            return;

                        if (!reader.TryReadInt32(out int encryptCode))
                            return;

                        var curCon = ConnectCodeGetConnection(connectCode);

                        if (curCon is not null)
                        {
                            var tempEndPoint = new IPEndPoint(IPAddress.Any, 0);
                            var ipEndPoint = (IPEndPoint)tempEndPoint.Create(socketAddress);

                            if (Params.AllowAddressRemapping || curCon.EndPoint.Address == ipEndPoint.Address)
                            {
                                // one final security check to ensure these are really the same connection, compare encryption codes

                                if (curCon.ConnectionConfig.EncryptCode == encryptCode)
                                {
                                    // remapping is allowed, remap ourselves to the address of the incoming request

                                    lock (_connectionGuard)
                                    {
                                        AddressHashTable.TryRemove(KeyValuePair.Create(curCon.SocketAddress, curCon));
                                        _connectLimiter.ConnectionRemoved(curCon.SocketAddress, CachedClock);

                                        // copy it, since the caller's socket address is the receive buffer, reused for the next packet
                                        var newAddress = new SocketAddress(socketAddress.Family, socketAddress.Size);
                                        socketAddress.Buffer.CopyTo(newAddress.Buffer);

                                        curCon.EndPoint = ipEndPoint;
                                        curCon.SocketAddress = newAddress;

                                        AddressHashTable.TryAdd(curCon.SocketAddress, curCon);
                                        _connectLimiter.ConnectionAdded(curCon.SocketAddress, CachedClock);
                                    }

                                    return;
                                }
                            }
                        }
                    }
                }

                // got a packet from somebody and we don't know who they are and the packet we got was not a connection request
                // just in case they are a previous client who thinks they are still connected, we will send them an internal
                // packet telling them that we don't know who they are
                if (Params.ReplyUnreachableConnection)
                {
                    // do not reply back with unreachable if the packet coming in is a terminate or unreachable packet itself
                    if (zeroByte != 0 || (zeroByte == 0 && packetType != (byte)UdpPacketType.UnreachableConnection && packetType != (byte)UdpPacketType.Terminate))
                    {
                        // since we do not have a connection-object associated with this incoming packet, there is no way we could
                        // encrypt it or add CRC bytes to it, since we have no idea what the other end of the connection is expecting
                        // in this regard.  As such, the UnreachableConnection packet (like the connect and confirm packets) is one
                        // of those internal packet types that is designated as not being encrypted or CRC'ed.
                        Span<byte> buf = [0, (byte)UdpPacketType.UnreachableConnection];

                        if (TryAdmitUnverifiedReply(buf.Length, data.Length, socketAddress))
                            ActualSend(buf, buf.Length, socketAddress);
                    }
                }
            }

            return;
        }

        con.ProcessRawPacket(data);
    }

    private TConnection? ConnectCodeGetConnection(int connectCode)
    {
        lock (_connectionGuard)
        {
            if (ConnectCodeHashTable.TryGetValue(connectCode, out var con))
                return con;

            return null;
        }
    }

    private void CallbackConnectRequest(TConnection con)
    {
        if (Params.EventQueuing)
        {
            var ce = AvailableEventBorrow();
            ce.SetEventData(CallbackEventType.ConnectRequest, con);
            EventListAppend(ce);
        }
        else
        {
            if (!OnConnectRequest(con))
                con.InternalDisconnect(0, DisconnectReason.ConnectionRefused);
        }
    }

    protected TConnection? AddressGetConnection(SocketAddress socketAddress)
    {
        lock (_connectionGuard)
        {
            if (AddressHashTable.TryGetValue(socketAddress, out var udpConnection))
                return udpConnection;
        }

        return null;
    }

    public void AddConnection(TConnection con)
    {
        lock (_connectionGuard)
        {
            ConnectionList.Add(con);

            if (AddressHashTable.TryAdd(con.SocketAddress, con))
                _connectLimiter.ConnectionAdded(con.SocketAddress, CachedClock);

            ConnectCodeHashTable.TryAdd(con.ConnectCode, con);
        }
    }

    /// <summary>
    /// How many connections this manager holds from the IP address of <paramref name="socketAddress"/> (any port).
    /// Only counted while a per-IP or connect-rate limit is set; 0 otherwise.
    /// </summary>
    public int ConnectionsFromAddress(SocketAddress socketAddress)
    {
        lock (_connectionGuard)
        {
            return _connectLimiter.ConnectionsFrom(socketAddress);
        }
    }

    // A refused client retries its connect request every second, and a flood refuses thousands, so log one a minute.
    private const int RefusalLogInterval = 60000;

    private UdpClockStamp _lastRefusalLogTime;
    private int _refusalsSinceLog;

    private UdpClockStamp _lastReplyRefusalLogTime;
    private int _replyRefusalsSinceLog;

    // the largest server status reply an application may write (the Login server's is 6 bytes)
    private const int MaxServerStatusReply = 64;

    // where a connect request says the largest packet its sender takes: a zero, the type, the protocol version, the connect
    // code, then this
    internal const int ConnectRequestSizeOffset = 10;

    // Requests ignored for their size have a line a minute of their own.  They use up no limit, so whoever sends them can
    // send as many as they like, and sharing the line would let them hide which connection limit was being hit.
    private UdpClockStamp _lastSizeRefusalLogTime;
    private int _sizeRefusalsSinceLog;

    private void LogRefusal(SocketAddress socketAddress, ConnectRefusal refusal, int askedSize = 0)
    {
        ref var lastLogTime = ref (refusal == ConnectRefusal.PacketSize ? ref _lastSizeRefusalLogTime : ref _lastRefusalLogTime);
        ref var sinceLog = ref (refusal == ConnectRefusal.PacketSize ? ref _sizeRefusalsSinceLog : ref _refusalsSinceLog);

        if (lastLogTime != 0 && CachedClockElapsed(lastLogTime) < RefusalLogInterval)
        {
            sinceLog++;
            return;
        }

        var why = refusal switch
        {
            ConnectRefusal.ServerFull => $"the server is full ({Params.MaxConnections} connections)",
            ConnectRefusal.AddressConnections => $"that address already has {Params.MaxConnectionsPerIp} connections, the most allowed",
            ConnectRefusal.AddressRate => $"that address opened {Params.ConnectRatePerIp} connections within {Params.ConnectRateWindow / 1000} s, the most allowed",
            ConnectRefusal.GlobalRate => $"{Params.ConnectRateGlobal} connections were opened within {Params.ConnectRateWindow / 1000} s, the most allowed",
            ConnectRefusal.PacketSize => $"it asked for packets of at most {askedSize} bytes, and the least allowed is {Params.MinRawPacketSize}",
            _ => "too many addresses are connecting at once"
        };

        if (sinceLog > 0)
            Logger.LogWarning("Ignored a connect request from {address}: {reason}. {count} other requests were ignored since the last line like this.", FormatAddress(socketAddress), why, sinceLog);
        else
            Logger.LogWarning("Ignored a connect request from {address}: {reason}.", FormatAddress(socketAddress), why);

        lastLogTime = CachedClock;
        sinceLog = 0;
    }

    // connections dropped at the starting timeout come as fast as strangers can connect, so they share a line a minute
    private UdpClockStamp _lastStartingTimeoutLogTime;
    private int _startingTimeoutsSinceLog;

    /// <summary>Counts, and now and then logs, a connection dropped at <see cref="UdpParams.StartingTimeout"/>.</summary>
    public void ReportStartingTimeout(UdpConnection con, long age)
    {
        lock (_statsGuard)
        {
            ManagerStats.StartingTimeoutDisconnects++;
        }

        if (_lastStartingTimeoutLogTime != 0 && CachedClockElapsed(_lastStartingTimeoutLogTime) < RefusalLogInterval)
        {
            _startingTimeoutsSinceLog++;
            return;
        }

        if (_startingTimeoutsSinceLog > 0)
            Logger.LogWarning("Disconnecting {connection}: it connected {seconds} s ago and still hasn't logged in (the limit is {limit} s). {count} other connections went the same way since the last line like this.", con, age / 1000, Params.StartingTimeout / 1000, _startingTimeoutsSinceLog);
        else
            Logger.LogWarning("Disconnecting {connection}: it connected {seconds} s ago and still hasn't logged in (the limit is {limit} s).", con, age / 1000, Params.StartingTimeout / 1000);

        _lastStartingTimeoutLogTime = CachedClock;
        _startingTimeoutsSinceLog = 0;
    }

    private void CountRefusal(ConnectRefusal refusal)
    {
        lock (_statsGuard)
        {
            switch (refusal)
            {
                case ConnectRefusal.ServerFull: ManagerStats.RefusedServerFull++; break;
                case ConnectRefusal.AddressConnections: ManagerStats.RefusedAddressConnections++; break;
                case ConnectRefusal.AddressRate: ManagerStats.RefusedAddressRate++; break;
                case ConnectRefusal.GlobalRate: ManagerStats.RefusedGlobalRate++; break;
                case ConnectRefusal.TooManyAddresses: ManagerStats.RefusedTooManyAddresses++; break;
                case ConnectRefusal.PacketSize: ManagerStats.RefusedPacketSize++; break;
            }
        }
    }

    public void IncrementFaultLimitDisconnects()
    {
        lock (_statsGuard)
        {
            ManagerStats.FaultLimitDisconnects++;
        }
    }

    public int Random()
    {
        return UdpMisc.Random(ref RandomSeed);
    }

    public void ActualSend(ReadOnlySpan<byte> data, int dataLen, SocketAddress socketAddress)
    {
        Interlocked.Exchange(ref LastSendTime, CachedClock);

        Interlocked.Add(ref ManagerStats.BytesSent, dataLen);
        Interlocked.Increment(ref ManagerStats.PacketsSent);

        // TODO: Simulation

        ActualSendHelper(data, dataLen, socketAddress);
    }

    private void ActualSendHelper(ReadOnlySpan<byte> data, int dataLen, SocketAddress socketAddress)
    {
        // TODO: Simulation

        if (!_driver.SocketSend(data.Slice(0, dataLen), socketAddress))
        {
            // assume a send error is a socket overflow, which we track only for statistical purposes
            lock (_statsGuard)
            {
                ManagerStats.SocketOverflowErrors++;
            }
        }
    }

    public void SetPriority(UdpConnection con, UdpClockStamp stamp)
    {
        lock (_connectionGuard)
        {
            // a disconnected connection has been taken out of the queue for good (RemoveConnection), but can still try to
            // schedule itself: the reliable packet whose handler disconnected it is acknowledged afterwards, for one.  Put
            // back, nothing would take it out again, and it would hold its slot and its memory for as long as the server runs
            if (con.Status == Status.Disconnected)
                return;

            // do not ever let anybody schedule themselves for processing time sooner then mMinimumScheduledStamp
            // otherwise, they could end up getting processing time multiple times in a single UdpManager::GiveTime iteration
            // of the priority queue, which under odd circumstances could result in an infinite loop
            if (stamp < MinimumScheduledStamp)
                stamp = MinimumScheduledStamp;

            PriorityQueue?.Add(con, stamp);
        }
    }

    public LogicalPacket CreatePacket(Span<byte> data, int dataLen, Span<byte> data2 = default, int dataLen2 = 0)
    {
        if (Params.PooledPacketMax > 0)
        {
            var totalLen = dataLen + dataLen2;

            if (totalLen <= Params.PooledPacketSize)
            {
                // TODO Pooling
                /* if (!PoolAvailableList.TryDequeue(out var lp))
                {
                    // create a new pooled packet to fulfil request
                    lp = new PooledLogicalPacket(Params.PooledPacketSize);
                } */

                var lp = new PooledLogicalPacket(Params.PooledPacketSize);

                lp.SetData(data, dataLen, data2, dataLen2);

                return lp;
            }
        }

        return UdpMisc.CreateQuickLogicalPacket(data, dataLen, data2, dataLen2);
    }

    public void CallbackRoutePacket(UdpConnection con, Span<byte> data)
    {
        if (Params.EventQueuing)
        {
            // Queued, the handlers run when the queue is delivered, so a connection sending packets faster than they run
            // would queue them without limit, and every other connection's packets would wait behind its own.
            // The limits are the connection's own: lower until the application has said who it is (see
            // UdpConnection.RaiseStartingLimits).
            var cost = QueuedPacketCost(data.Length);
            var maxCount = con.MaxQueuedPackets;
            var maxBytes = con.MaxQueuedBytes;
            var overCount = maxCount > 0 && con.QueuedPackets >= maxCount;
            var overBytes = maxBytes > 0 && (long)con.QueuedBytes + cost > maxBytes;

            if (overCount || overBytes)
            {
                lock (_statsGuard)
                {
                    ManagerStats.QueueLimitDisconnects++;
                }

                // The packets are still encrypted here, so their kind can't be read without the connection's cipher; the
                // commonest sizes tell a burst of one kind (a zone load) from a flood.  They aren't worked out for a
                // connection still at the starting limits: working them out walks every waiting event, and such a
                // connection can go over its limits with a single datagram, as often as it can connect.
                Logger.LogWarning("Disconnecting {connection}: it sent packets faster than their handlers run, and went over the {limit} limit. Waiting: {count} packets holding {bytes} bytes (limits: {maxCount} packets, {maxBytes} bytes). Commonest sizes waiting (bytes x count): {sizes}.",
                    con, overCount ? "packet count" : "memory", con.QueuedPackets, con.QueuedBytes, maxCount, maxBytes,
                    con.AtStartingQueueLimits ? "not listed at the starting limits" : DescribeQueuedSizes(con));

                con.InternalDisconnect(0, DisconnectReason.CorruptPacket);
                return;
            }

            Interlocked.Increment(ref con.QueuedPackets);
            Interlocked.Add(ref con.QueuedBytes, cost);

            var ce = AvailableEventBorrow();
            var packet = CreatePacket(data, data.Length);
            ce.SetEventData(CallbackEventType.RoutePacket, con, packet);
            EventListAppend(ce);
        }
        else
        {
            con.OnRoutePacket(data);
        }
    }

    // The most packets that failed their CRC check one connection may have waiting for OnCrcReject while events are queued.
    // Such a packet proves nothing about who sent it: anyone who knows a player's address can send them, as fast as they
    // like.  So they never disconnect the connection, nor count towards its MaxQueuedPacketsPerConnection, or they could
    // have the player dropped; and since the event only tells the application, the ones over this are dropped instead of
    // queued (CrcRejectedPackets still counts them).
    internal const int MaxQueuedCrcRejects = 8;

    public void CallbackCrcReject(UdpConnection con, Span<byte> data)
    {
        if (Params.EventQueuing)
        {
            if (con.QueuedCrcRejects >= MaxQueuedCrcRejects)
                return;

            Interlocked.Increment(ref con.QueuedCrcRejects);

            var ce = AvailableEventBorrow();
            var packet = CreatePacket(data, data.Length);
            ce.SetEventData(CallbackEventType.CrcReject, con, packet);
            EventListAppend(ce);
        }
        else
        {
            con.OnCrcReject(data);
        }
    }

    public void CallbackPacketCorrupt(UdpConnection con, Span<byte> data, UdpCorruptionReason reason)
    {
        if (Params.EventQueuing)
        {
            var ce = AvailableEventBorrow();
            var packet = CreatePacket(data, data.Length);
            ce.SetEventData(CallbackEventType.PacketCorrupt, con, packet);
            ce.Reason = reason;
            EventListAppend(ce);
        }
        else
        {
            con.OnPacketCorrupt(data, reason);
        }
    }

    public void CallbackConnectComplete(UdpConnection con)
    {
        if (Params.EventQueuing)
        {
            var ce = AvailableEventBorrow();
            ce.SetEventData(CallbackEventType.ConnectComplete, con);
            EventListAppend(ce);
        }
        else
        {
            con.OnConnectComplete();
        }
    }

    public void SendPortAlive(SocketAddress socketAddress)
    {
        Span<byte> buf = [0, (byte)UdpPacketType.PortAlive];
        _driver.SocketSendPortAlive(buf, socketAddress);
    }

    public void KeepUntilDisconnected(UdpConnection udpConnection)
    {
        lock (_disconnectPendingGuard)
        {
            DisconnectPendingList.Add(udpConnection);
        }
    }

    public void RemoveConnection(UdpConnection con)
    {
        lock (_connectionGuard)
        {
            if (PriorityQueue is not null)
                PriorityQueue.Remove(con);

            if (con is not TConnection conInstance)
                return;

            // Only this connection's own entries: another connection may hold the same connect code (the client picks
            // it), and removing by key alone took that one's entry out instead (Evergrove).
            ConnectCodeHashTable.TryRemove(KeyValuePair.Create(conInstance.ConnectCode, conInstance));

            // The limiter counted this connection only if it got the address's entry (AddConnection), so it is told only
            // if this connection still had it. The list is left either way: a connection that never had the entry would
            // otherwise stay in it for good, and count towards MaxConnections.
            if (AddressHashTable.TryRemove(KeyValuePair.Create(conInstance.SocketAddress, conInstance)))
                _connectLimiter.ConnectionRemoved(conInstance.SocketAddress, CachedClock);

            ConnectionList.Remove(conInstance);
        }
    }

    public void CallbackTerminated(UdpConnection con)
    {
        if (Params.EventQueuing)
        {
            var ce = AvailableEventBorrow();
            ce.SetEventData(CallbackEventType.Terminated, con);
            EventListAppend(ce);
        }
        else
        {
            con.OnTerminated();
        }
    }

    public virtual bool OnConnectRequest(UdpConnection udpConnection)
    {
        return false;
    }

    private CallbackEvent AvailableEventBorrow()
    {
        lock (_availableEventGuard)
        {
            var ce = AvailableEventList.First?.Value;

            if (ce is not null)
                AvailableEventList.RemoveFirst();
            else
                ce = new CallbackEvent();

            return ce;
        }
    }

    private void AvailableEventReturn(CallbackEvent ce)
    {
        lock (_availableEventGuard)
        {
            if (AvailableEventList.Count < Params.CallbackEventPoolMax)
            {
                AvailableEventList.AddFirst(ce);
            }
        }
    }

    // what a queued packet's event and list node hold beside its data (see QueuedPacketCost)
    internal const int QueuedEventOverhead = 128;

    /// <summary>
    /// The memory a packet of <paramref name="length"/> bytes holds while it waits in the event queue, which is what
    /// <see cref="UdpParams.MaxQueuedBytesPerConnection"/> counts: <see cref="CreatePacket"/> gives a small packet a buffer of
    /// <see cref="UdpParams.PooledPacketSize"/> whatever its length, plus the event and its list node. Counting the length
    /// alone let tiny packets hold far more memory than the limit says.
    /// </summary>
    internal int QueuedPacketCost(int length) => Math.Max(length, Params.PooledPacketSize) + QueuedEventOverhead;

    /// <summary>
    /// The five commonest sizes among a connection's packets waiting in the event queue, as "size x count" pairs, for the
    /// queue-limit warning. It walks the whole queue, so it runs only when a connection is disconnected for its queue.
    /// </summary>
    internal string DescribeQueuedSizes(UdpConnection con)
    {
        var sizes = new Dictionary<int, int>();

        lock (_eventListGuard)
        {
            foreach (var ce in EventList)
            {
                if (ce.EventType != CallbackEventType.RoutePacket || ce.Source != con || ce.Payload is null)
                    continue;

                var len = ce.Payload.GetDataLen();
                sizes[len] = sizes.GetValueOrDefault(len) + 1;
            }
        }

        if (sizes.Count == 0)
            return "none";

        return string.Join(", ", sizes.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(5).Select(p => $"{p.Key} x {p.Value}"));
    }

    private void EventListAppend(CallbackEvent ce)
    {
        lock (_eventListGuard)
        {
            EventList.AddLast(ce);

            if (ce.Payload is not null)
            {
                EventListBytes += ce.Payload.GetDataLen();
            }
        }
    }

    private CallbackEvent? EventListPop()
    {
        lock (_eventListGuard)
        {
            var ce = EventList.First?.Value;

            if (ce is not null)
            {
                EventList.RemoveFirst();
                EventListBytes -= ce.Payload?.GetDataLen() ?? 0;
            }

            return ce;
        }
    }

    public TConnection? EstablishConnection(string serverAddress, int serverPort = 0, UdpClockStamp timeout = 0)
    {
        lock (_giveTimeGuard)
        {
            var portIndex = serverAddress.IndexOf(':');

            if (portIndex > 0)
            {
                int.TryParse(serverAddress.AsSpan(portIndex + 1), out serverPort);
                serverAddress = serverAddress.Substring(0, portIndex);
            }

            // can't connect to no ip/port
            if (string.IsNullOrEmpty(serverAddress) || serverPort == 0)
                return null;

            if (ConnectionList.Count >= Params.MaxConnections)
                return null;

            if (!_driver.GetHostByName(out var destIp, serverAddress))
                return null; // could not resolve name

            var endPoint = new IPEndPoint(destIp, serverPort);
            var socketAddress = endPoint.Serialize();

            // first, see if we already have a connection object managing this ip/port, if we do, then fail
            var con = AddressGetConnection(socketAddress);

            if (con is not null)
                return null;

            con = ActivatorUtilities.CreateInstance<TConnection>(_serviceProvider, this, socketAddress, timeout);

            AddConnection(con);

            return con;
        }
    }

    public void GetStats(out UdpManagerStatistics stats)
    {
        lock (_statsGuard)
        {
            stats = ManagerStats;

            // TODO Pooling
            // stats.PoolAvailable = PoolAvailableList.Count;
            // stats.PoolCreated = PoolCreatedList.Count;

            lock (_disconnectPendingGuard)
            {
                stats.DisconnectPendingCount = DisconnectPendingList.Count;
            }

            stats.ConnectionCount = ConnectionList.Count;
            stats.EventListCount = EventList.Count;
            stats.EventListBytes = EventListBytes;
            stats.ElapsedTime = CachedClockElapsed(ManagerStatsResetTime);
        }
    }

    public void ResetStats()
    {
        lock (_statsGuard)
        {
            ManagerStatsResetTime = CachedClock;
            ManagerStats.Reset();
        }
    }

    public void IncrementCrcRejectedPackets()
    {
        lock (_statsGuard)
        {
            ManagerStats.CrcRejectedPackets++;
        }
    }
    public void IncrementOrderRejectedPackets()
    {
        lock (_statsGuard)
        {
            ManagerStats.OrderRejectedPackets++;
        }
    }

    public void IncrementDuplicatePacketsReceived()
    {
        lock (_statsGuard)
        {
            ManagerStats.DuplicatePacketsReceived++;
        }
    }

    public void IncrementResentPacketsAccelerated()
    {
        lock (_statsGuard)
        {
            ManagerStats.ResentPacketsAccelerated++;
        }
    }

    public void IncrementResentPacketsTimedOut()
    {
        lock (_statsGuard)
        {
            ManagerStats.ResentPacketsTimedOut++;
        }
    }

    public void IncrementApplicationPacketsSent()
    {
        lock (_statsGuard)
        {
            ManagerStats.ApplicationPacketsSent++;
        }
    }

    public void IncrementApplicationPacketsReceived()
    {
        lock (_statsGuard)
        {
            ManagerStats.ApplicationPacketsReceived++;
        }
    }

    public void IncrementCorruptPacketErrors()
    {
        lock (_statsGuard)
        {
            ManagerStats.CorruptPacketErrors++;
        }
    }

    /// <summary>
    /// Writes the reply to a server status request into <paramref name="reply"/> and returns its length, or 0 for no reply.
    /// Anyone can send the request, from a forged address, so the manager sends the reply only if it is no larger than the
    /// request and the requester's address is within <see cref="UdpParams.UnverifiedReplyRatePerIp"/>.
    /// </summary>
    public virtual int OnServerStatusRequest(Span<byte> reply)
    {
        return 0;
    }

    private void SendServerStatus(SocketAddress socketAddress, int requestLength)
    {
        Span<byte> reply = stackalloc byte[MaxServerStatusReply];

        var replyLength = OnServerStatusRequest(reply);

        if (replyLength <= 0)
            return;

        if (TryAdmitUnverifiedReply(replyLength, requestLength, socketAddress))
            ActualSend(reply, replyLength, socketAddress);
    }

    /// <summary>
    /// Decides whether to answer a request from an address that hasn't proven it owns that address (it could be forged):
    /// only if the reply is no larger than the request, so the server can't amplify a flood, and the address is within
    /// <see cref="UdpParams.UnverifiedReplyRatePerIp"/>, so it can't relay one at a single victim either.  A refusal is
    /// counted and logged at most once per minute; the request goes unanswered.
    /// </summary>
    public bool TryAdmitUnverifiedReply(int replyLength, int requestLength, SocketAddress socketAddress)
    {
        var tooLarge = replyLength > requestLength;
        var logIt = false;
        var othersSinceLog = 0;

        lock (_replyGuard)
        {
            if (!tooLarge && _replyLimiter.TryAdmit(socketAddress, CachedClock))
                return true;

            if (_lastReplyRefusalLogTime != 0 && CachedClockElapsed(_lastReplyRefusalLogTime) < RefusalLogInterval)
            {
                _replyRefusalsSinceLog++;
            }
            else
            {
                logIt = true;
                othersSinceLog = _replyRefusalsSinceLog;

                _lastReplyRefusalLogTime = CachedClock;
                _replyRefusalsSinceLog = 0;
            }
        }

        lock (_statsGuard)
        {
            if (tooLarge)
                ManagerStats.RefusedReplySize++;
            else
                ManagerStats.RefusedReplyRate++;
        }

        if (logIt)
        {
            var why = tooLarge
                ? $"the {replyLength} byte reply would be larger than the {requestLength} byte request"
                : $"that address was sent {Params.UnverifiedReplyRatePerIp} replies within {Params.UnverifiedReplyWindow / 1000} s, the most allowed";

            if (othersSinceLog > 0)
                Logger.LogWarning("Didn't answer a request from {address}: {reason}. {count} other requests went unanswered since the last line like this.", FormatAddress(socketAddress), why, othersSinceLog);
            else
                Logger.LogWarning("Didn't answer a request from {address}: {reason}.", FormatAddress(socketAddress), why);
        }

        return false;
    }

    internal int ReplyLimiterTrackedAddresses
    {
        get
        {
            lock (_replyGuard)
            {
                return _replyLimiter.TrackedAddresses;
            }
        }
    }

    public virtual void Dispose()
    {
        lock (_connectionGuard)
        {
            var connectionList = ConnectionList.ToFrozenSet();

            foreach (var connection in connectionList)
            {
                if (connection is null)
                    continue;

                connection.InternalDisconnect(0, DisconnectReason.ManagerDeleted);
            }
        }

        lock (_disconnectPendingGuard)
        {
            DisconnectPendingList.Clear();
        }

        // TODO Pooling
        /* lock (_poolGuard)
        {
            PoolCreatedList.Clear();
        } */

        if (Params.LingerDelay != 0)
        {
            // sleep momentarily before closing socket to give it a chance to empty the socket buffer if there is something in it
            _driver.Sleep(Params.LingerDelay);
        }

        CloseSocket();
    }
}
