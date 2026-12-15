using System;

namespace Sanctuary.Core.Logging;

/// <summary>
/// Which connection's packet this thread is handling, so that the lines its handlers log count against that connection's
/// <see cref="ClientLogAllowance"/>. A player connection enters it around each packet it hands to the handlers, so it
/// covers the synchronous part of each packet handler. Work that isn't that has none and its lines are never limited: a
/// zone's tick, a background service, work a handler queues to run later (<c>QueueWork</c>), and code outside the
/// handlers with loggers of its own (the game's services).
/// </summary>
public static class ClientLogScope
{
    [ThreadStatic]
    private static ClientLogAllowance? _allowance;

    [ThreadStatic]
    private static object? _owner;

    /// <summary>The allowance of the connection whose packet is being handled on this thread, or null.</summary>
    public static ClientLogAllowance? Current => _allowance;

    /// <summary>The connection whose packet is being handled on this thread, for the held-back line.</summary>
    public static object? CurrentOwner => _owner;

    /// <summary>Until the returned value is disposed, lines logged on this thread count against <paramref name="allowance"/>.</summary>
    public static Entered Enter(ClientLogAllowance allowance, object owner)
    {
        var entered = new Entered(_allowance, _owner);

        _allowance = allowance;
        _owner = owner;

        return entered;
    }

    /// <summary>
    /// Until the returned value is disposed, lines logged on this thread count against no connection: for work a packet
    /// handler runs on behalf of everyone (other players' held logins, say), which no one client should be charged for.
    /// </summary>
    public static Entered Leave()
    {
        var entered = new Entered(_allowance, _owner);

        _allowance = null;
        _owner = null;

        return entered;
    }

    public readonly struct Entered : IDisposable
    {
        private readonly ClientLogAllowance? _previousAllowance;
        private readonly object? _previousOwner;

        internal Entered(ClientLogAllowance? previousAllowance, object? previousOwner)
        {
            _previousAllowance = previousAllowance;
            _previousOwner = previousOwner;
        }

        public void Dispose()
        {
            _allowance = _previousAllowance;
            _owner = _previousOwner;
        }
    }
}
