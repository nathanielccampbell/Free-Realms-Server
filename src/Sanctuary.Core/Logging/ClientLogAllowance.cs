using System;

namespace Sanctuary.Core.Logging;

/// <summary>
/// How many log lines one connection's packets may still cause. A client can send a packet the server refuses, or one
/// that names an id it doesn't know, as often as it likes, and many handlers log each one. The log files take a fixed
/// number of lines a minute for everyone together, so without a share per connection one client could use them all up
/// and keep every other line, real errors included, out of the log. Each connection gets <see cref="Burst"/> lines, then
/// one more every <see cref="RefillMilliseconds"/>; the lines over that are counted, not written, and the next line
/// written says how many there were.
/// </summary>
public sealed class ClientLogAllowance
{
    /// <summary>The lines a connection may cause at once.</summary>
    public const int Burst = 30;

    /// <summary>After the burst, one more line every this many milliseconds: 15 a minute.</summary>
    public const int RefillMilliseconds = 4000;

    private readonly object _lock = new();
    private readonly Func<long> _nowMilliseconds;

    private int _lines = Burst;
    private long _lastRefill;
    private int _heldBack;

    public ClientLogAllowance(Func<long>? nowMilliseconds = null)
    {
        _nowMilliseconds = nowMilliseconds ?? (() => Environment.TickCount64);
        _lastRefill = _nowMilliseconds();
    }

    /// <summary>Lines counted and not written since the last one that was.</summary>
    public int HeldBack
    {
        get
        {
            lock (_lock)
                return _heldBack;
        }
    }

    /// <summary>
    /// Whether one more line may be written. If so, <paramref name="heldBack"/> is how many lines were held back before
    /// it (the caller says so in the log); if not, this line is counted among them.
    /// </summary>
    public bool TryUse(out int heldBack)
    {
        lock (_lock)
        {
            var now = _nowMilliseconds();
            var earned = (now - _lastRefill) / RefillMilliseconds;

            if (earned > 0)
            {
                _lines = (int)Math.Min(Burst, _lines + earned);
                _lastRefill += earned * RefillMilliseconds;
            }

            if (_lines == Burst)
                _lastRefill = now;

            if (_lines > 0)
            {
                _lines--;
                heldBack = _heldBack;
                _heldBack = 0;
                return true;
            }

            _heldBack++;
            heldBack = 0;
            return false;
        }
    }
}
