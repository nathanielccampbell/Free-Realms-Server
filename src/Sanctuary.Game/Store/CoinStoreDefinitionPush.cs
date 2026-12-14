using System.Collections.Generic;

using Sanctuary.Core.Collections;

namespace Sanctuary.Game.Store;

/// <summary>
/// Sends a player every coin store item's definition once per login, a batch at a time, before they open the Coin Shop.
/// </summary>
/// <remarks>
/// A Coin Shop tile is drawn from the item's definition, once, when its page is built. Opening the shop makes the client
/// ask for every definition it lacks (about 17,000, one request each), and a tile whose definition hadn't arrived when
/// its page was built stays blank until the page is built again (Nate's playtest, 2026-12-13: scrolling away and back
/// filled them in). With every definition already cached, the client has nothing to ask for and every tile is drawn
/// whole. The player's zone sends a batch each tick while the connection has little waiting, so the push (about 3.5 MB
/// in 173 batches) never crowds out a zone load or a slow connection.
/// </remarks>
public sealed class CoinStoreDefinitionPush
{
    /// <summary>Definitions in one packet, as the item definition request handler sends (about 20 KB).</summary>
    public const int BatchSize = 100;

    /// <summary>
    /// Reliable bytes that may wait for the connection before the next batch goes. Well under the 512 KB backlog the
    /// Gateway disconnects a connection for keeping a minute (PlayerUdpOptions.ReliableBacklogBytes).
    /// </summary>
    public const int MaxPendingBytes = 64 * 1024;

    /// <summary>Whether the next batch may go, with <paramref name="pendingReliableBytes"/> waiting for the connection.</summary>
    public static bool CanSendNext(int pendingReliableBytes) => pendingReliableBytes <= MaxPendingBytes;

    private readonly object _lock = new();

    // The index of the next id to look at, or -1 before the push starts.
    private int _next = -1;

    private bool _done;

    /// <summary>Whether the push has started and has ids left.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_lock)
                return _next >= 0 && !_done;
        }
    }

    /// <summary>Starts the push. Only the first call does anything: a login pushes once.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_next < 0)
                _next = 0;
        }
    }

    /// <summary>
    /// The next ids to send, in <paramref name="itemIds"/>'s order: at most <paramref name="batchSize"/> of them, skipping
    /// any already in <paramref name="sent"/> (a definition request may have sent them), and adding each one returned to
    /// it. Empty before <see cref="Start"/> and once every id has been sent; the push is then finished.
    /// </summary>
    public List<int> NextBatch(IReadOnlyList<int> itemIds, ConcurrentSet<int> sent, int batchSize = BatchSize)
    {
        var batch = new List<int>();

        lock (_lock)
        {
            if (_next < 0 || _done)
                return batch;

            while (_next < itemIds.Count && batch.Count < batchSize)
            {
                var itemId = itemIds[_next++];

                if (sent.TryAdd(itemId))
                    batch.Add(itemId);
            }

            if (_next >= itemIds.Count)
                _done = true;
        }

        return batch;
    }
}
