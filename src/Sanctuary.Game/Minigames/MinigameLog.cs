using Microsoft.Extensions.Logging;

using Sanctuary.Core.Logging;
using Sanctuary.Game.Minigames.Mimic;

namespace Sanctuary.Game.Minigames;

/// <summary>
/// Which minigame log lines are records (<see cref="ClientLogLimitingLogger.Record"/>), never held back by the
/// connection's share of the log. Only lines the server itself paces: a client can close a game and open the next at
/// once, as often as it likes, so a line every game writes (a loss, a refused win) is the client's to repeat.
/// </summary>
public static class MinigameLog
{
    /// <summary>
    /// A Cooking result's event id: a record for a win the server accepted, which its own clock paces (the rounds can't
    /// be played faster, <see cref="MimicGame"/>); none for a loss or a refused win.
    /// </summary>
    public static EventId ForMimicResult(MimicResult result) => result == MimicResult.Won ? ClientLogLimitingLogger.Record : default;
}
