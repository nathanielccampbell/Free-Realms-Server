using System;
using System.Net;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Sanctuary.Core.Configuration;
using Sanctuary.Core.Cryptography;
using Sanctuary.Core.IO;
using Sanctuary.Database;
using Sanctuary.Core.Logging;
using Sanctuary.Login.Handlers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;
using Sanctuary.UdpLibrary;
using Sanctuary.UdpLibrary.Enumerations;
using Sanctuary.Core.Helpers;

namespace Sanctuary.Login;

public class LoginConnection : LoginServerConnection
{
    private readonly ILogger _logger;
    private readonly ClientLogAllowance _logAllowance = new();

    private ICipher _cipher;
    private bool _useEncryption = true; // Hardcoded in the client.

    public ulong UserId { get; set; }

    /// <summary>The account's stored password hash when this connection signed in (<see cref="StillSignedIn"/>).</summary>
    public string? PasswordAtSignIn { get; set; }

    /// <summary>
    /// Whether this connection's sign-in still stands. A password change signs the account out everywhere, and this
    /// connection can stay open at character select long after it. When the password is no longer the one it signed
    /// in with, the connection is signed out and closed, and the caller does nothing more for it.
    /// </summary>
    public bool StillSignedIn(DatabaseContext dbContext)
    {
        if (AccountSignIn.StillStands(dbContext, UserId, PasswordAtSignIn))
            return true;

        _logger.LogWarning("{connection} is signed out: the password of user {UserId} was changed after it signed in.", this, UserId);

        UserId = 0;
        PasswordAtSignIn = null;

        Disconnect();

        return false;
    }

    /// <summary>Whether this connection's second LoginRequest has been logged (LoginRequestHandler logs it once).</summary>
    public bool LoggedTwiceLogin { get; set; }

    public LoginConnection(ILogger<LoginConnection> logger, IOptionsMonitor<LoginServerOptions> options, LoginServer loginServer, SocketAddress socketAddress, int connectCode) : base(options, loginServer, socketAddress, connectCode)
    {
        _logger = logger;

        _cipher = new CipherRC4();

        // Hardcoded in the client.
        _cipher.Initialize(Convert.FromBase64String("F70IaxuU8C/w7FPXY1ibXw=="));
    }


    public override void OnTerminated()
    {
        base.OnTerminated();

        var reason = DisconnectReason == DisconnectReason.OtherSideTerminated
            ? OtherSideDisconnectReason
            : DisconnectReason;

        _logger.LogInformation("{connection} disconnected. {reason}", this, reason);

        if (_logAllowance.HeldBack is var heldBack and > 0)
            _logger.LogInformation("{connection}'s packets caused {count} more log lines that were held back.", this, heldBack);
    }

    public override void OnRoutePacket(Span<byte> data)
    {
        // A connection that is closing (a refused login waiting for its reply to arrive) handles nothing more. One
        // datagram can carry many packets, and without this each of them would be handled, and logged, in turn.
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

        // Before signing in, a client sends its LoginRequest (and perhaps asks for the server list). Anything else
        // before then isn't a real client's: it counts as a fault (five disconnect it) and is never handled or
        // logged, so a connection that hasn't signed in can't write a line per packet, or run the database queries
        // the other handlers make.
        if (UserId == 0 && (!reader.TryRead(out byte earlyOpCode) || earlyOpCode is not (LoginRequest.OpCode or ServerListRequest.OpCode)))
        {
            ReportFault();
            return;
        }

        reader.Reset();

        if (!reader.TryRead(out byte opCode))
        {
            _logger.LogError("Failed to read opcode from packet. ( Data: {data} )", PacketLog.Hex(data));
            return;
        }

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
                LoginRequest.OpCode => LoginRequestHandler.HandlePacket(this, data),
                CharacterCreateRequest.OpCode => CharacterCreateRequestHandler.HandlePacket(this, data),
                CharacterLoginRequest.OpCode => CharacterLoginRequestHandler.HandlePacket(this, data),
                CharacterDeleteRequest.OpCode => CharacterDeleteRequestHandler.HandlePacket(this, data),
                CharacterSelectInfoRequest.OpCode => CharacterSelectInfoRequestHandler.HandlePacket(this),
                ServerListRequest.OpCode => ServerListRequestHandler.HandlePacket(this),
                TunnelAppPacketClientToServer.OpCode => TunnelAppPacketClientToServerHandler.HandlePacket(this, data),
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
            reader.Reset();
            System.Diagnostics.Debug.WriteLine(reader.ReadExternalLoginPacketName());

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

        _logger.LogError("[CrcReject] UserId: {userid}, Data: {data} ({count} from this connection so far, logged once a minute at most)", UserId, PacketLog.Hex(data), stats.CrcRejectedPackets);
    }

    public override void OnPacketCorrupt(Span<byte> data, UdpCorruptionReason reason)
    {
        _logger.LogError("[PacketCorrupt] UserId: {userid}, Reason: {reason}, Data: {data}", UserId, reason, PacketLog.Hex(data));
    }

    public void SendTunneled(ISerializablePacket packet, bool reliable = true, bool secure = false)
    {
        var packetTunneledClientPacket = new TunnelAppPacketServerToClient
        {
            Payload = packet.Serialize()
        };

        Send(packetTunneledClientPacket, reliable, secure);
    }

    public void Send(ISerializablePacket packet, bool reliable = true, bool secure = false)
    {
        var data = packet.Serialize();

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

    public void ForceDisconnect(int reason)
    {
        var packet = new ForceDisconnect
        {
            Reason = reason
        };

        Send(packet);

        Disconnect();
    }

    #region Packet Compression

    protected override int DecryptUserSupplied(Span<byte> destData, Span<byte> sourceData)
    {
        if (!Options.UseCompression)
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
        if (!Options.UseCompression)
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