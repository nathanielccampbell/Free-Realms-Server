using System;
using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;

namespace Sanctuary.Game;

/// <summary>
/// Work for the Gateway's main loop: the one thread that handles every packet, and with it everything that changes a
/// player's items or coins. Work posted here runs between two packets, never beside one.
/// </summary>
public sealed class MainLoop(ILogger<MainLoop> logger)
{
    private readonly ConcurrentQueue<Action> _work = new();

    /// <summary>Queues work, from any thread.</summary>
    public void Post(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        _work.Enqueue(work);
    }

    /// <summary>
    /// Runs the work that is waiting now; what it posts itself waits for the next call. Main loop only. True when there was
    /// any. An exception ends only the work that threw it: one that left here would end the Gateway.
    /// </summary>
    public bool RunPosted()
    {
        var waiting = _work.Count;

        for (var i = 0; i < waiting && _work.TryDequeue(out var work); i++)
        {
            try
            {
                work();
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Work posted to the main loop failed.");
            }
        }

        return waiting > 0;
    }
}
