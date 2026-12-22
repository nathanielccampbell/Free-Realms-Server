using System;
using System.Diagnostics;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

using CommunityToolkit.Mvvm.Input;

using Launcher.Helpers;
using Launcher.Models;
using Launcher.ViewModels;

using NLog;

using Velopack;

namespace Launcher;

public partial class App : Application
{
    private readonly Logger _logger;

    private Main _main = null!;
    private Window _window = null!;

    // Releases come from this repository's GitHub Releases, over HTTPS (see launcher/README.md). Never from the
    // game server: an update is a program the launcher runs, and a break-in on the server mustn't reach players.
    private static readonly UpdateManager? _updateManager = UpdateSource.TryCreate(Constants.UpdateRepositoryUrl, out var source)
        ? new UpdateManager(source)
        : null;

    public static SemanticVersion CurrentVersion => _updateManager?.CurrentVersion ?? new SemanticVersion(0, 0, 0);

    public App()
    {
        _logger = LogManager.GetCurrentClassLogger();
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // The name is set at build time (Directory.Build.props), so it overrides the placeholder in Texts.axaml.
        Resources["Text.Title"] = Constants.Title;

#if DEBUG
        this.AttachDeveloperTools();
#endif
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime applicationLifetime)
            return;

        var main = new Views.Main();

        _main = main.ViewModel;
        _window = main;

        applicationLifetime.MainWindow = main;

        main.Show();

        base.OnFrameworkInitializationCompleted();
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public static async Task CheckForUpdatesAsync()
    {
        if (Current is not App app)
            throw new InvalidOperationException();

        try
        {
            if (_updateManager is null)
            {
                app._logger.Warn("Updates are off: {Url} is not an https://github.com/ repository.", Constants.UpdateRepositoryUrl);
            }
            else if (_updateManager.IsInstalled)
            {
                app._main.Message = GetText("Text.Main.CheckingForUpdates");

                var updateInfo = await _updateManager.CheckForUpdatesAsync();

                if (updateInfo is null)
                {
                    app._main.Message = GetText("Text.Main.NoUpdatesFound");

                    await Task.Delay(500);

                    app._main.Message = string.Empty;
                }
                else
                {
                    await _updateManager.DownloadUpdatesAsync(updateInfo, p =>
                    {
                        app._main.Message = GetText("Text.Main.Downloading", updateInfo.TargetFullRelease.Version, p);
                    });

                    app._main.Message = GetText("Text.Main.Relaunching");

                    await Task.Delay(500);

                    // Restarting ends the process without closing the window, so sign-ins held in memory are cancelled here.
                    app._main.SignOutAllOnExit(TimeSpan.FromSeconds(3));

                    _updateManager.ApplyUpdatesAndRestart(updateInfo);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            app._logger.Error(ex, "Error checking for updates");
            AddNotification(GetText("Text.Main.UpdateError"), true);
        }
    }

    public static Window GetWindow()
    {
        if (Current is not App app)
            throw new InvalidOperationException();

        return app._window;
    }

    public static string GetText(string key, params object?[] args)
    {
        if (Current is not App)
            throw new InvalidOperationException();

        if (Current.FindResource(key) is not string text)
            return $"#{key}";

        return string.Format(text, args);
    }

    public static void AddNotification(string message, bool isError = false)
    {
        if (Current is not App app)
            throw new InvalidOperationException();

        var notice = new Notification
        {
            IsError = isError,
            Message = message
        };

        app._logger.Log(isError ? LogLevel.Error : LogLevel.Info, message);
        app._main.OnReceiveNotification(notice);
    }

    /// <summary>Whether a dialog is open (the player may be typing in it).</summary>
    public static bool IsPopupOpen => Current is App app && app._main.Popup is not null;

    public static void ShowPopup(Popup popup, bool process = false)
    {
        if (Current is not App app)
            throw new InvalidOperationException();

        if (app._main.Popup?.InProgress ?? false)
            return;

        app._main.Popup = popup;

        if (process)
            ProcessPopup();
    }

    public static async void ProcessPopup()
    {
        if (Current is not App app)
            throw new InvalidOperationException();

        try
        {
            if (app._main.Popup is null)
                return;

            if (!app._main.Popup.Validate())
                return;

            app._main.Popup.InProgress = true;

            var finished = await app._main.Popup.ProcessAsync();

            if (finished)
                app._main.Popup = null;
            else
                app._main.Popup.InProgress = false;
        }
        catch (Exception ex)
        {
            // Catch this, because it's a fire and forget method, to prevent crashes.
            Debug.WriteLine(ex);

            // And let go of the dialog: left "in progress" it could be neither closed nor replaced.
            if (Current is App { _main.Popup: { } popup })
                popup.InProgress = false;
        }
    }

    public static void CancelPopup()
    {
        if (Current is not App app)
            throw new InvalidOperationException();

        if (app._main.Popup?.InProgress ?? true)
            return;

        app._main.Popup = null;
    }
}
