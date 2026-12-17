using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Avalonia.Threading;

using Launcher.Helpers;

using NLog;

namespace Launcher.ViewModels;

// Starting the game once a sign-in has produced a session. Moved here from Login so that Play with a signed-in
// account (Server.PlayWithAccountAsync) starts it the same way the sign-in dialog does.
public partial class Server
{
    /// <summary>
    /// Starts the game with a session from <c>/login</c> or <c>/session</c>. Shared by the sign-in dialog and by Play
    /// with a signed-in account.
    /// </summary>
    internal async Task LaunchClientAsync(string sessionId, string? serverArguments)
    {
        if (!Dx9Helper.IsInstalled())
        {
            await NotifyDirectX9MissingAsync();
            return;
        }

        var arguments = LaunchArguments.Build(Info.LoginServer, sessionId, Settings.Instance.Locale.ToString(), serverArguments);

        // The folder that was checked, which may be one the player chose (ClientDirectoryOverride).
        var workingDirectory = ClientDirectory;
        var executablePath = Path.Combine(workingDirectory, Constants.ClientExecutableName);

        // Checked again here, right before starting it: the folder can change while the login popup is open.
        if (!await CheckClientPinAsync())
            return;

        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false
        };

        // Platform-specific process startup logic
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            var winePath = WineHelper.GetPath();

            if (string.IsNullOrEmpty(winePath))
            {
                App.AddNotification("Unable to launch the game, wine is not installed.", true);

                return;
            }

            startInfo.FileName = winePath;
            startInfo.ArgumentList.Add(Constants.ClientExecutableName);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            startInfo.FileName = executablePath;
        }
        else
        {
            App.AddNotification("Unable to launch the game, your operating system is not supported.", true);

            return;
        }

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        Process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        Process.Exited += ClientProcessExited;

        // If the game closes right away because it couldn't start its graphics, say so (Helpers/ClientCrash.cs).
        var launchedUtc = DateTime.UtcNow;
        var logPath = ClientCrash.LogPath(workingDirectory);
        Process.Exited += (_, _) => OnClientExited(launchedUtc, logPath);

        try
        {
            Process.Start();
        }
        catch (Exception ex)
        {
            App.AddNotification("An error occurred while launching the game. Please try again.", true);

            _logger.Error(ex, "Failed to start the client process for server: {Name}.", Info.Name);

            Process?.Dispose();
            Process = null;
        }
    }

    /// <summary>
    /// The game process ended. Off the UI thread (Exited is raised on the thread pool): reads the end of the client's log
    /// only when the game ran briefly, then shows <see cref="NotEnoughResources"/> on the UI thread.
    /// </summary>
    private static void OnClientExited(DateTime launchedUtc, string logPath)
    {
        try
        {
            var ranFor = DateTime.UtcNow - launchedUtc;

            if (ranFor >= ClientCrash.QuickExit || !ClientCrash.ShouldWarn(ranFor, ClientCrash.LogShowsDisplayFailure(logPath, launchedUtc)))
                return;

            LogManager.GetCurrentClassLogger().Warn("The game closed {seconds:0} s after Play: it couldn't start its graphics (G25).",
                ranFor.TotalSeconds);

            Dispatcher.UIThread.Post(ShowNotEnoughResources);
        }
        catch (Exception ex)
        {
            LogManager.GetCurrentClassLogger().Error(ex, "Failed to check why the game closed.");
        }
    }

    private static void ShowNotEnoughResources()
    {
        var window = App.GetWindow();

        if (window.WindowState == Avalonia.Controls.WindowState.Minimized)
            window.WindowState = Avalonia.Controls.WindowState.Normal;

        window.Activate();

        // An open dialog isn't replaced (it may hold what the player was typing); the message goes to the
        // notifications instead.
        if (App.IsPopupOpen)
            App.AddNotification(App.GetText("Text.Lodge.NoResources.Title"), true);
        else
            App.ShowPopup(new NotEnoughResources());
    }

    private async Task NotifyDirectX9MissingAsync()
    {
        App.AddNotification("Unable to launch the game, DirectX 9 is not available.", true);

        await Task.Delay(500);

        try
        {
            var window = App.GetWindow();

            await window.Launcher.LaunchUriAsync(new Uri(Constants.DirectXDownloadUrl));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to open the DirectX download page automatically.");

            App.AddNotification($"""
                                 Could not open the DirectX download page.
                                 Please open this URL manually: {Constants.DirectXDownloadUrl}
                                 """, true);
        }
    }
}
