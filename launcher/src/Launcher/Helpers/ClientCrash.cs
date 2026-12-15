using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Launcher.Helpers;

/// <summary>
/// Tells when the game closed right after Play because it couldn't start its graphics: error G25, "failed
/// ConstructDisplay3D". Direct3D refuses the client a device when another program holds the graphics card (another game,
/// say), and the client logs it and quits (Nate's playtest, 2026-12-15). Without this the player only saw the game
/// vanish, and SOE's dead knowledge base open in the browser (WebAPI now empties that URL).
/// </summary>
/// <remarks>
/// Only a yes or no leaves this class. The log names the command line the client was started with, which carries the
/// login's session id, so its text is never logged, shown or kept.
/// </remarks>
public static class ClientCrash
{
    /// <summary>A failure to start the graphics ends the game within seconds; a real session lasts far longer.</summary>
    public static readonly TimeSpan QuickExit = TimeSpan.FromSeconds(90);

    /// <summary>The end of the log that is read. A failed start writes about 2 KB in all.</summary>
    internal const int TailBytes = 16 * 1024;

    /// <summary>The client's first line on each start: only what comes after the last one is this start's.</summary>
    internal const string StartMarker = "Starting the game client.";

    // What FreeRealms.exe logs when it gives up (0x0092b170): "Failed to construct the 3D display. Exiting.", then
    // "failed ConstructDisplay3D", the G25 message.
    private static readonly string[] FailureMarkers = ["failed ConstructDisplay3D", "Failed to construct the 3D display"];

    /// <summary>The client's own log, in its folder.</summary>
    public static string LogPath(string clientDirectory) => Path.Combine(clientDirectory, "Logs", "FreeRealms.log");

    /// <summary>Whether the last start in <paramref name="tail"/> (the end of the log) failed to start the graphics.</summary>
    public static bool ShowsDisplayFailure(string tail)
    {
        var start = tail.LastIndexOf(StartMarker, StringComparison.Ordinal);
        var lastStart = start >= 0 ? tail[start..] : tail;

        foreach (var marker in FailureMarkers)
        {
            if (lastStart.Contains(marker, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether the log at <paramref name="logPath"/>, written since <paramref name="launchedUtc"/>, shows the last start
    /// failing to start the graphics. False when there is no such log, it predates this launch, or it can't be read.
    /// </summary>
    public static bool LogShowsDisplayFailure(string logPath, DateTime launchedUtc)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var file = new FileInfo(logPath);

                // A log from an earlier start (this one never got as far as writing it) says nothing about this one.
                if (!file.Exists || file.LastWriteTimeUtc < launchedUtc - TimeSpan.FromSeconds(2))
                    return false;

                using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.Seek(Math.Max(0, stream.Length - TailBytes), SeekOrigin.Begin);

                // Latin-1 decodes any byte; the markers are plain ASCII.
                using var reader = new StreamReader(stream, Encoding.Latin1);

                return ShowsDisplayFailure(reader.ReadToEnd());
            }
            catch (IOException) when (attempt < 2)
            {
                // The client may still hold the file for a moment as it exits.
                Thread.Sleep(250);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>Whether to tell the player: a game that closed soon after Play, with its log showing why.</summary>
    public static bool ShouldWarn(TimeSpan ranFor, bool logShowsDisplayFailure) =>
        ranFor >= TimeSpan.Zero && ranFor < QuickExit && logShowsDisplayFailure;
}
