using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Avalonia.Collections;
using Avalonia.Platform.Storage;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Launcher.Helpers;
using Launcher.Models;

using NLog;

using Velopack;

namespace Launcher.ViewModels;

public partial class Main : ObservableObject
{
    private readonly Logger _logger = LogManager.GetCurrentClassLogger();

    [ObservableProperty]
    private Popup? popup;

    [ObservableProperty]
    private Server? activeServer;

    [ObservableProperty]
    private string message = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VersionText))]
    private SemanticVersion version = App.CurrentVersion;

    /// <summary>"Launcher version 1.2.3", in Settings.</summary>
    public string VersionText => App.GetText("Text.Settings.About.Version", Version);

    public AvaloniaList<Server> Servers { get; } = [];
    public AvaloniaList<Notification> Notifications { get; } = [];

    public Main()
    {
#if DEBUG && DESIGNMODE
        if (Avalonia.Controls.Design.IsDesignMode)
        {
            Servers.Clear();

            for (var i = 0; i < 20; i++)
                Servers.Add(new Server());
        }
#endif

        // Subscribe to changes in the server list from settings to keep the UI in sync.
        Settings.Instance.ServerInfoList.CollectionChanged += ServerInfoList_CollectionChanged;
    }

    private void ServerInfoList_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex != -1)
        {
            var serverInfo = Settings.Instance.ServerInfoList[e.NewStartingIndex];

            AddAndCheck(new Server(serverInfo, this));
        }
        else if (e.Action == NotifyCollectionChangedAction.Remove && e.OldStartingIndex != -1)
        {
            Servers.RemoveAt(e.OldStartingIndex);
            // If ActiveServer was removed, set to null
            if (ActiveServer != null && !Servers.Contains(ActiveServer))
                ActiveServer = null;
        }
    }

    public void OnLoad()
    {
        foreach (var serverInfo in Settings.Instance.ServerInfoList)
        {
            AddAndCheck(new Server(serverInfo, this));
        }

        if (Settings.Instance.ServerInfoList.Count == 0)
        {
            _logger.Info("No servers found in settings. Adding the default server {Url}.", Constants.DefaultServerUrl);

            _ = AddServer.TryAddServerAsync(Constants.DefaultServerUrl);
        }

        // Players don't think to press the update button, so the launcher checks each time it starts. A new release
        // downloads and restarts the launcher; the button still checks again later.
        CheckForUpdatesCommand.Execute(null);
    }

    /// <summary>
    /// Adds a server to the list and checks its status quietly, so every card in the sidebar shows Online, Offline or
    /// Locked, not only the selected one. Errors only raise toasts for the selected server (<see cref="Server.OnShowAsync"/>).
    /// </summary>
    private void AddAndCheck(Server server)
    {
        Servers.Add(server);

        _ = CheckQuietlyAsync(server);
    }

    private async Task CheckQuietlyAsync(Server server)
    {
        try
        {
            await server.RefreshStatusAsync(notify: false);
        }
        catch (Exception ex)
        {
            _logger.Warn(ex, "The start-up status check failed for '{Name}'.", server.Info.Name);
        }
    }

    [RelayCommand]
    public Task CheckForUpdates() => App.CheckForUpdatesAsync();

    [RelayCommand]
    public void ShowSettings()
    {
        var window = App.GetWindow();

        var dialog = new Views.Settings(this);
        dialog.ShowDialog(window);
    }

    [RelayCommand]
    public void ShowAddServer() => App.ShowPopup(new AddServer());

    [RelayCommand]
    public async Task OpenLogsAsync()
    {
        bool result;

        try
        {
            var window = App.GetWindow();

            var directoryInfo = new DirectoryInfo(Constants.LogsDirectory);

            result = await window.Launcher.LaunchDirectoryInfoAsync(directoryInfo);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Error opening logs directory.");

            result = false;
        }

        if (!result)
            App.AddNotification("Unable to open logs directory.", true);
    }

    /// <summary>
    /// Signs out of every server, for when the launcher closes: a sign-in kept in memory counts towards the server's
    /// limit of PCs for up to 12 hours, so it is cancelled rather than abandoned. Best effort and bounded: the player
    /// is closing the window, so a slow or unreachable server must not hold it open (the sign-in expires by itself).
    /// </summary>
    public void SignOutAllOnExit(TimeSpan limit)
    {
        // A Play that is on the wire holds its token out: it signs out the token it brings back (the player is signed
        // out now), so wait for it too, inside the same window.
        var trades = Servers.Select(server => server.Account.WhenIdle).Where(t => !t.IsCompleted).ToList();
        var pending = Servers.Select(server => server.DetachAccount()).OfType<PendingLogout>().ToList();

        if (pending.Count == 0 && trades.Count == 0)
            return;

        try
        {
            // On the thread pool, so a wait here can't be blocked by the UI thread that is waiting.
            Task.Run(async () =>
            {
                using var cancellation = new System.Threading.CancellationTokenSource(limit);
                using var httpClient = HttpHelper.CreateHttpClient(followRedirects: false);

                var waits = pending.Select(p => (Task)p.SendAsync(httpClient, cancellation.Token))
                    .Concat(trades.Select(t => t.WaitAsync(cancellation.Token)));

                try
                {
                    await Task.WhenAll(waits);
                }
                catch (OperationCanceledException)
                {
                    // Out of time: the rest of the sign-ins expire by themselves.
                }
            }).Wait(limit + TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            _logger.Warn(ex, "Signing out on exit failed.");
        }
    }

    [RelayCommand]
    public void DeleteServer()
    {
        if (ActiveServer == null)
            return;

        if (ActiveServer.IsDownloading)
        {
            App.AddNotification("Cannot delete server while download is in progress.", true);
            return;
        }

        // Show a confirmation dialog before deleting
        App.ShowPopup(new DeleteServer(ActiveServer.Info, ActiveServer));
    }

    public void OnReceiveNotification(Notification notification)
    {
        // Limit the number of visible notifications
        if (Notifications.Count >= 3)
            Notifications.RemoveAt(0);

        Notifications.Add(notification);

        // Wait for a few seconds before removing the notification. Errors stay longer, so they can be read.
        Task.Run(async () =>
        {
            await Task.Delay(notification.IsError ? 8000 : 3000);

            Notifications.Remove(notification);
        });
    }
}