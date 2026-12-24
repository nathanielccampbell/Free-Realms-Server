using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Media;
using Avalonia.Platform.Storage;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Downloader;

using HashDepot;

using Launcher.Helpers;
using Launcher.Models;

using LiveMarkdown.Avalonia;

using NLog;

namespace Launcher.ViewModels;

public partial class Server : ObservableObject
{
    private readonly Main _main = null!;
    private readonly Logger _logger = LogManager.GetCurrentClassLogger();

    private static SolidColorBrush WhiteBrush = new(Colors.White);
    private static SolidColorBrush GreenBrush = new(Color.FromRgb(35, 165, 90));
    private static SolidColorBrush YellowBrush = new(Color.FromRgb(204, 204, 0));
    private static SolidColorBrush RedBrush = new(Color.FromRgb(242, 63, 67));

    [ObservableProperty]
    private ServerInfo info = null!;

    [ObservableProperty]
    private bool isEnabled;

    [ObservableProperty]
    private string statusMessage = string.Empty;

    // Starts as "Checking…" until the first probe answers, so a card never claims Offline before it has asked.
    [ObservableProperty]
    private string status = App.GetText("Text.ServerStatus.Refreshing");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen))]
    private bool isLocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen), nameof(ShowPlayers))]
    private bool isChecking = true;

    [ObservableProperty]
    private int onlinePlayers;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen), nameof(ShowPlayers))]
    private bool isOnline;

    /// <summary>Online and accepting players: the server card's filled dot. Locked, Offline and Checking get a hollow one.</summary>
    public bool IsOpen => IsOnline && !IsLocked && !IsChecking;

    /// <summary>The card's "N playing", shown for Online and Locked once a check has answered.</summary>
    public bool ShowPlayers => IsOnline && !IsChecking;

    [ObservableProperty]
    private Process? process;

    [ObservableProperty]
    private IBrush? serverStatusFill = WhiteBrush;

    [ObservableProperty]
    private bool isDownloading = false;

    [ObservableProperty]
    private ObservableStringBuilder markdownBuilder = new();

    // One status check at a time per server: the quiet start-up check and a refresh the player asked for share it.
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    // Set when the server's client manifest offered a FreeRealms.exe that failed the pin.
    private volatile bool _refusedClientExecutable;

    // Set when the server's client manifest listed a code file, which servers may not add.
    private volatile bool _refusedServerCode;

    public Server()
    {
#if DEBUG && DESIGNMODE
        if (Avalonia.Controls.Design.IsDesignMode)
        {
            var faker = new Bogus.Faker();

            Info = new ServerInfo
            {
                Url = "https://example.com",
                Name = $"{faker.Name.FirstName()}'s Server",
                Description = faker.Lorem.Paragraphs(5),
                SavePath = "Name",
                LoginServer = "127.0.0.1:20042",
                WebApiUrl = "https://example.com"
            };
        }
#endif
    }

    public Server(ServerInfo info, Main main)
    {
        Info = info;
        _main = main;
    }

    public async Task OnShowAsync()
    {
        MarkdownBuilder.Clear();
        MarkdownBuilder.Append(Info.Description);

        await Task.WhenAll(RefreshInstallStateAsync(), RefreshCommand.ExecuteAsync(null));
    }

    public void ClientProcessExited(object? sender, EventArgs e)
    {
        Process?.Dispose();
        Process = null;
    }

    [RelayCommand]
    private async Task OpenUriAsync(LinkClickedEventArgs args)
    {
        if (args.HRef is { IsAbsoluteUri: true, Scheme: "http" or "https" } url)
        {
            var window = App.GetWindow();

            await window.Launcher.LaunchUriAsync(url);
        }
    }

    /// <summary>Opens the repository this launcher and Evergrove's server are built from.</summary>
    [RelayCommand]
    private Task OpenSourceCodeAsync() => App.GetWindow().Launcher.LaunchUriAsync(new Uri(Constants.UpdateRepositoryUrl));

    [RelayCommand(AllowConcurrentExecutions = false)]
    public Task RefreshAsync() => RefreshStatusAsync(notify: true);

    /// <summary>
    /// Fetches the server's manifest and probes its login server. <paramref name="notify"/> is false for the start-up
    /// check of every server in the list, so servers the player isn't looking at don't raise error toasts.
    /// </summary>
    public async Task RefreshStatusAsync(bool notify)
    {
        await _refreshGate.WaitAsync();

        try
        {
            IsChecking = true;

            await RefreshStatusCoreAsync(notify);
        }
        finally
        {
            IsChecking = false;
            _refreshGate.Release();
        }
    }

    private async Task RefreshStatusCoreAsync(bool notify)
    {
        Status = App.GetText("Text.ServerStatus.Refreshing");
        IsUnsupported = false;

        ServerStatusFill = YellowBrush;

        if (!string.IsNullOrEmpty(Info.Url))
        {
        try
        {
                var result = await HttpHelper.GetServerManifestAsync(Info.Url);

                if (result.Result != ManifestResult.Success || result.ServerManifest is null)
                {
                    if (notify)
                    {
                        App.AddNotification($"""
                                             Failed to get server info.
                                             {result.Error}
                                             """, true);
                    }

                    _logger.Error("Failed to get server manifest for: {Url}: {Error}.", Info.Url, result.Error);

                    switch (result.Result)
                    {
                        case ManifestResult.UnsupportedVersion:
                            ServerStatusFill = RedBrush;
                            Status = App.GetText("Text.ServerStatus.UnsupportedVersion");
                            IsUnsupported = true;
                            break;

                        default:
                            ServerStatusFill = RedBrush;
                            Status = App.GetText("Text.ServerStatus.Offline");
                            break;
                    }

                    IsOnline = false;
                    IsEnabled = false;

                    return;
                }

                var serverManifest = result.ServerManifest;

                Info.Name = serverManifest.Name;
                Info.Description = serverManifest.Description;

                Info.WebApiUrl = serverManifest.WebApiUrl;

                // The manifest decides where the sign-in address is. A device token only goes to the address that
                // issued it, so if that changed, the sign-in ends here rather than at the next Play.
                CheckAccountAddress();

                Info.LoginServer = serverManifest.LoginServer;
                Info.ClientUrl = serverManifest.ClientUrl;

                Settings.Instance.Save();
            }
            catch (Exception ex)
            {
                ServerStatusFill = RedBrush;
                Status = App.GetText("Text.ServerStatus.Offline");
                IsOnline = false;

                if (notify)
                {
                    App.AddNotification(ex is InsecureTransportException
                        ? App.GetText("Text.WebApi.Insecure")
                        : App.GetText("Text.WebApi.ServerDown"), true);
                }

                _logger.Error(ex, "An exception was thrown while getting server info for: {Url}.", Info.Url);

                IsEnabled = false;

                return;
            }
        }

        try
        {
            var serverStatus = await ServerStatusHelper.GetAsync(Info.LoginServer);

            IsOnline = serverStatus.IsOnline;
            IsLocked = serverStatus.IsOnline && serverStatus.IsLocked;

            if (serverStatus.IsOnline)
            {
                Status = App.GetText(serverStatus.IsLocked
                    ? "Text.ServerStatus.Locked"
                    : "Text.ServerStatus.Online");

                OnlinePlayers = serverStatus.OnlinePlayers;

                ServerStatusFill = serverStatus.IsLocked
                    ? RedBrush
                    : GreenBrush;
            }
            else
            {
                Status = App.GetText("Text.ServerStatus.Offline");

                OnlinePlayers = 0;
                ServerStatusFill = RedBrush;
            }
        }
        catch (Exception ex)
        {
            ServerStatusFill = RedBrush;
            Status = App.GetText("Text.ServerStatus.Offline");
            IsOnline = false;

            _logger.Error(ex, "Error refreshing server status for: '{Name}'.", Info.Name);

            if (notify)
                App.AddNotification("Unable to refresh server status.", true);
        }

        IsEnabled = true;
        }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task PlayAsync()
    {
        try
        {
            await PlayCoreAsync();
        }
        finally
        {
            // Whatever happened, the bar goes back to what the folder looks like now (Paused and Failed stay).
            await RefreshInstallStateAsync();
        }
    }

    private async Task PlayCoreAsync()
    {
        if (Process != null)
        {
            App.AddNotification("Unable to launch, the game is already open.", true);

            _logger.Warn("Unable to launch, the game is already open for server: '{Name}'.", Info.Name);

            return;
        }

        // The official client comes first: every file pinned, repaired from the official download, and code that
        // isn't part of it moved out. A server's own file list can only add data files on top.
        if (!await EnsureOfficialClientAsync())
        {
            StatusMessage = string.Empty;

            return;
        }

        if (!string.IsNullOrEmpty(Info.Url))
        {
            var (found, clientManifest) = await GetClientManifestAsync();

            if (!found)
                return;

            // Null when the server doesn't host the game files: the player's own copy in the client folder is used.
            if (clientManifest is not null)
            {
                StatusMessage = App.GetText("Text.Server.VerifyClientFiles");

                if (!await VerifyClientFilesAsync(clientManifest))
                {
                    StatusMessage = string.Empty;

                    return;
                }
            }

            if (clientManifest is not null && !clientManifest.Languages.Contains(Settings.Instance.Locale))
            {
                StatusMessage = string.Empty;

                var selectedLanguage = Locale.LocaleMap[Settings.Instance.Locale];
                var supportedLanguages = clientManifest.Languages.Select(l => Locale.LocaleMap[l]);

                App.AddNotification($"""
                                     The selected language "{selectedLanguage}" is not supported by this server.
                                     Please choose a supported language and try again.
                                     Supported languages:
                                     {string.Join(Environment.NewLine, supportedLanguages)}
                                     """, true);

            return;
        }
        }

        if (!IsOnline)
        {
            StatusMessage = string.Empty;

            App.AddNotification(App.GetText("Text.Server.GameServerOffline"), true);

            return;
        }

        StatusMessage = string.Empty;

        // Before logging in, so a session isn't spent on a game the launcher won't start.
        if (!await CheckClientPinAsync())
            return;

        // Signed in on this PC: trade the token for a session, with no password. Inside Play's single-run guard, so the
        // token is never sent twice at once.
        if (Account.IsSignedIn)
        {
            await PlayWithAccountAsync();

            return;
        }

        // All checks passed, show the login popup
        App.ShowPopup(new Login(this));
    }

    /// <summary>
    /// Play with a device token from this launcher's sign-in (task B): <c>/session</c>, then the game. What can go
    /// wrong, and what the player is told: docs/webapi.md ("POST /session").
    /// </summary>
    private async Task PlayWithAccountAsync()
    {
        StatusMessage = App.GetText("Text.Login.Loading");

        SessionTrade trade;

        try
        {
            // No redirects: the token goes to the address that issued it and nowhere else.
            using var httpClient = HttpHelper.CreateWebApiHttpClient();

            // On the thread pool, so closing the launcher can wait for it (with the UI thread blocked) and still see it finish.
            var url = Info.WebApiUrl;

            trade = await Task.Run(() => Account.TradeAsync(httpClient, url));
        }
        finally
        {
            StatusMessage = string.Empty;
        }

        NotifyAccountChanged();

        switch (trade.Outcome)
        {
            case SessionOutcome.Ready when trade.Session is { } session:
                await LaunchClientAsync(session.SessionId, session.LaunchArguments);
                break;

            case SessionOutcome.SignInEnded:
                _logger.Info("The sign-in on this PC for server '{Name}' ended: {Status}.", Info.Name, trade.Result?.Status);

                App.ShowPopup(new Login(this, App.GetText("Text.Session.Ended"), Account.LastUsername));
                break;

            case SessionOutcome.AddressChanged:
                _logger.Warn("The sign-in address of server '{Name}' is not the one that issued the sign-in: signed out.", Info.Name);

                App.AddNotification(App.GetText("Text.Session.AddressChanged"), true);
                break;

            case SessionOutcome.Banned:
                App.AddNotification(App.GetText("Text.Login.Banned"), true);
                break;

            case SessionOutcome.TryLater:
                App.AddNotification(App.GetText("Text.Session.TryLater", WebApiClient.FormatWait(trade.RetryAfter)), true);
                break;

            case SessionOutcome.Failed when trade.Result is { } result:
                _logger.Warn("Play with a sign-in failed for server '{Name}': {Status} (HTTP {HttpStatus}).", Info.Name, result.Status, (int?)result.HttpStatus);

                App.AddNotification(WebApiMessages.Describe(result, isLogin: false), true);
                break;

            default:
                // Busy, or signed out while the answer was on its way: nothing to start.
                break;
        }
    }

    /// <summary>
    /// Signs out of this server: forgets the sign-in at once, then tells the server so (best effort, so a failure is only
    /// logged: a sign-in nobody can cancel expires by itself). The remembered username stays.
    /// </summary>
    [RelayCommand]
    public async Task SignOutAsync()
    {
        var pending = Account.Detach();

        NotifyAccountChanged();

        await SendSignOutAsync(pending);
    }

    /// <summary>Tells the address that issued a token that it is no longer wanted. Best effort; a failure is only logged.</summary>
    private async Task SendSignOutAsync(PendingLogout? pending)
    {
        if (pending is null)
            return;

        try
        {
            // No redirects: the token goes to the address that issued it and nowhere else.
            using var httpClient = HttpHelper.CreateWebApiHttpClient();

            if (!await pending.SendAsync(httpClient))
                _logger.Info("The server '{Name}' couldn't be told about the sign-out. The sign-in ends by itself.", Info.Name);
        }
        catch (Exception ex)
        {
            _logger.Info(ex, "The server '{Name}' couldn't be told about the sign-out. The sign-in ends by itself.", Info.Name);
        }
    }

    /// <summary>
    /// Forgets the sign-in and returns what to tell the server, for <see cref="Main.SignOutAllAsync"/> when the launcher
    /// closes. Doesn't touch the sidebar: the window is going away.
    /// </summary>
    internal PendingLogout? DetachAccount() => Account.Detach();

    /// <summary>
    /// After the manifest was refreshed: ends the sign-in if the sign-in address is no longer the one that issued it.
    /// </summary>
    private void CheckAccountAddress()
    {
        if (!Account.DropIfAddressChanged(Info.WebApiUrl, out var pending))
            return;

        _logger.Warn("The sign-in address of server '{Name}' changed: signed out.", Info.Name);

        App.AddNotification(App.GetText("Text.Session.AddressChanged"), true);

        NotifyAccountChanged();

        // To the address that issued the token, not the new one. Not awaited: the refresh doesn't wait for it.
        _ = SendSignOutAsync(pending);
    }

    [RelayCommand]
    public async Task OpenFolderAsync()
    {
        bool result;

        try
        {
            var window = App.GetWindow();

            var folderPath = Path.Combine(Constants.SavePath, Info.SavePath);

            var directoryInfo = new DirectoryInfo(folderPath);

            result = await window.Launcher.LaunchDirectoryInfoAsync(directoryInfo);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Error opening client folder directory.");

            result = false;
        }

        if (!result)
            App.AddNotification("Unable to open server directory.", true);
    }

    /// <summary>
    /// Lets a returning player use the game folder they already have instead of downloading the client again. The
    /// folder is checked and repaired against the official client on the next Play, like the launcher's own.
    /// </summary>
    [RelayCommand]
    public async Task ChooseClientFolderAsync()
    {
        var folders = await App.GetWindow().StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = App.GetText("Text.Server.ChooseClientFolder.Title"),
            AllowMultiple = false
        });

        var folder = folders.Count == 0 ? null : folders[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(folder))
            return;

        if (!File.Exists(Path.Combine(folder, Constants.ClientExecutableName)))
        {
            App.AddNotification(App.GetText("Text.Server.ChooseClientFolder.NoGame", Constants.ClientExecutableName), true);
            return;
        }

        if (!SetClientDirectoryOverride(folder))
            return;

        _logger.Info("Server '{Name}' now uses the client in {Folder}.", Info.Name, folder);

        App.AddNotification(App.GetText("Text.Server.ChooseClientFolder.Chosen", folder), false);
    }

    /// <summary>Goes back to the launcher's own game folder after <see cref="ChooseClientFolderAsync"/>. Deletes nothing.</summary>
    [RelayCommand]
    public void UseLauncherClientFolder()
    {
        if (!HasChosenClientFolder)
            return;

        if (!SetClientDirectoryOverride(null))
            return;

        _logger.Info("Server '{Name}' now uses the launcher's own client folder.", Info.Name);

        App.AddNotification(App.GetText("Text.Server.UseLauncherClientFolder.Done", ClientDirectory), false);
    }

    // The sidebar's account block, for the selected server. Accounts belong to a server, so it changes with the
    // selection. It shows one of three things: signed in (this launcher holds a device token from the server, in memory
    // only, until it closes: project-notes/launcher-saved-login-tasks.md, task B), the remembered username, or neither.
    // A server that gives no device token (a stock server, or one with them off) is never "signed in": Play asks for the
    // password every time and the block shows the remembered username, as before.

    /// <summary>Who is signed in on this PC for this server, in memory only.</summary>
    public AccountSession Account { get; } = new();

    /// <summary>The username the Login popup remembered for this server, or null.</summary>
    public string? RememberedUsername => Info.RememberUsername && !string.IsNullOrEmpty(Info.Username) ? Info.Username : null;

    public bool HasRememberedUsername => RememberedUsername is not null;

    public bool IsSignedIn => Account.IsSignedIn;

    /// <summary>The name the block shows: the signed-in account, else the remembered username.</summary>
    public string? AccountName => Account.Username ?? RememberedUsername;

    public string AccountInitial => AccountName is { Length: > 0 } name ? name[..1].ToUpperInvariant() : string.Empty;

    // Exactly one of these three is true.
    public bool ShowSignedIn => IsSignedIn;
    public bool ShowRemembered => !IsSignedIn && HasRememberedUsername;
    public bool ShowNotSignedIn => !IsSignedIn && !HasRememberedUsername;

    /// <summary>Called after the signed-in account or the remembered username changed.</summary>
    public void NotifyAccountChanged()
    {
        OnPropertyChanged(nameof(RememberedUsername));
        OnPropertyChanged(nameof(HasRememberedUsername));
        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(AccountName));
        OnPropertyChanged(nameof(AccountInitial));
        OnPropertyChanged(nameof(ShowSignedIn));
        OnPropertyChanged(nameof(ShowRemembered));
        OnPropertyChanged(nameof(ShowNotSignedIn));
    }

    /// <summary>
    /// The sidebar's Sign in. The game files are checked before the password is asked for, so this is Play: its Login
    /// popup is the sign-in form. A server with device tokens then keeps the player signed in for the next Plays; any
    /// other uses the password for this one launch only.
    /// </summary>
    /// <remarks>
    /// Doesn't wait for Play, so the link isn't disabled (and doesn't lose keyboard focus) while the files are checked;
    /// the Sign in dialog then returns focus to it. Play itself refuses a second run.
    /// </remarks>
    [RelayCommand]
    private void SignIn()
    {
        if (PlayCommand.CanExecute(null))
            _ = PlayCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void Register() => App.ShowPopup(new Register(this));

    /// <summary>The sidebar's Change password. Needs no game files, so unlike Sign in it doesn't go through Play.</summary>
    [RelayCommand]
    private void ChangePassword() => App.ShowPopup(new ChangePassword(Info, Account.IsSignedIn ? Account.Username : null, OnPasswordChanged));

    /// <summary>
    /// The server signed the account out on every PC when its password changed. If that's the account this PC is signed in
    /// to, its token is dead too: it's dropped now (no /logout, the server already revoked it), so the next Play asks for
    /// the new password instead of failing with "your sign-in ended".
    /// </summary>
    private void OnPasswordChanged(string username)
    {
        if (!Account.IsSignedIn || !string.Equals(Account.Username, username.TrimEnd(' '), System.StringComparison.OrdinalIgnoreCase))
            return;

        Account.Detach();
        NotifyAccountChanged();
    }

    /// <summary>Forgets the remembered username (the Login popup's "Remember Username", unticked).</summary>
    [RelayCommand]
    private void ForgetUsername()
    {
        Info.RememberUsername = false;
        Info.Username = null;
        Settings.Instance.Save();

        NotifyAccountChanged();
    }

    /// <summary>
    /// True for Evergrove itself (the launcher's default server), which gets the designed welcome copy. Any other
    /// server shows its own description instead.
    /// </summary>
    public bool IsDefaultServer => IsSameServer(Info?.Url, Constants.DefaultServerUrl);

    internal static bool IsSameServer(string? url, string defaultUrl)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var server) || !Uri.TryCreate(defaultUrl, UriKind.Absolute, out var other))
            return false;

        return server.Scheme == other.Scheme
               && string.Equals(server.IdnHost, other.IdnHost, StringComparison.OrdinalIgnoreCase)
               && server.Port == other.Port
               && server.AbsolutePath.TrimEnd('/') == other.AbsolutePath.TrimEnd('/');
    }

    /// <summary>True while the player's own game folder is used instead of the launcher's.</summary>
    public bool HasChosenClientFolder => !string.IsNullOrEmpty(Info.ClientDirectoryOverride);

    public string UseLauncherClientFolderTooltip => App.GetText("Text.Server.UseLauncherClientFolder.Tooltip", Info.ClientDirectoryOverride ?? string.Empty);

    private bool SetClientDirectoryOverride(string? folder)
    {
        // Never while the folder is being checked or repaired, or the game is running from it.
        if (IsDownloading || Process is not null)
        {
            App.AddNotification(App.GetText("Text.Server.ClientFolderBusy"), true);
            return false;
        }

        if (string.Equals(Info.ClientDirectoryOverride, folder, StringComparison.OrdinalIgnoreCase))
            return true;

        Info.ClientDirectoryOverride = folder;
        Settings.Instance.Save();

        // The cache is keyed by file name only, so entries from the other folder must not vouch for this one.
        try
        {
            File.Delete(ClientCheckCachePath);
        }
        catch (Exception ex)
        {
            _logger.Warn(ex, "Couldn't delete the client check cache.");
        }

        OnPropertyChanged(nameof(HasChosenClientFolder));
        OnPropertyChanged(nameof(UseLauncherClientFolderTooltip));

        // A different folder: whatever Paused or Failed said was about the old one.
        _ = RefreshInstallStateAsync(force: true);

        return true;
    }

    private string ClientBaseUrl => string.IsNullOrEmpty(Info.ClientUrl) ? Info.Url : Info.ClientUrl;

    /// <summary>The game folder: the launcher's own, or one the player chose. Checked, repaired and started from here.</summary>
    public string ClientDirectory => string.IsNullOrEmpty(Info.ClientDirectoryOverride)
        ? Path.Combine(Constants.SavePath, Info.SavePath, "Client")
        : Info.ClientDirectoryOverride;

    private string ClientCheckCachePath => Path.Combine(Constants.SavePath, Info.SavePath, "ClientCheck.cache");

    private ClientVerifier CreateClientVerifier() => new(
        ClientPinSet.Official,
        ClientDirectory,
        ClientCheckCachePath,
        async (relativePath, cancellationToken) =>
        {
            var url = Constants.OfficialClientUrl + string.Join('/', ClientPinSet.Normalize(relativePath).Split('/').Select(Uri.EscapeDataString));
            var response = await HttpHelper.DownloadHttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            response.EnsureSuccessStatusCode();

            return await response.Content.ReadAsStreamAsync(cancellationToken);
        },
        ClientMods.AcceptedVariants);

    /// <summary>
    /// Checks the client folder against the official client, repairs what's missing or changed from the official
    /// download, and moves code that isn't part of the official client into the quarantine folder. False when the
    /// game mustn't be started; the reason has been shown.
    /// </summary>
    private async Task<bool> EnsureOfficialClientAsync()
    {
        var verifier = CreateClientVerifier();

        IsDownloading = true;

        using var pause = new CancellationTokenSource();
        _pause = pause;
        var token = pause.Token;

        BeginProgress(InstallStage.Checking);

        try
        {
            var check = await verifier.CheckAsync(new Progress<(int Done, int Total)>(p =>
            {
                _checkDone = p.Done;
                _checkTotal = p.Total;
                StatusMessage = App.GetText("Text.Server.CheckingGameFiles", p.Done, p.Total);
            }), token);

            if (check.UnknownCode.Count > 0)
            {
                var quarantine = Path.Combine(Constants.SavePath, Info.SavePath, Constants.QuarantineDirectory,
                    DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture));
                var stuck = verifier.Quarantine(check.UnknownCode, quarantine);

                _logger.Warn("Moved {Count} unofficial code file(s) out of {Directory}: {Files}.",
                    check.UnknownCode.Count - stuck.Count, ClientDirectory, string.Join(", ", check.UnknownCode));

                if (stuck.Count > 0)
                {
                    App.AddNotification(App.GetText("Text.Server.UnofficialCodeStuck", string.Join(Environment.NewLine, stuck.Take(10))), true);

                    EndProgress(null);

                    return false;
                }

                App.AddNotification(App.GetText("Text.Server.UnofficialCodeMoved", check.UnknownCode.Count, quarantine), false);
            }

            if (check.Bad.Count > 0)
            {
                _logger.Info("Repairing {Count} client file(s) from the official download.", check.Bad.Count);

                // Counted against the whole client, so a resumed download carries on from where it paused and files
                // already in place count as done.
                _downloadTotal = ClientPinSet.Official.All.Sum(pin => pin.Size);
                _downloadBase = Math.Max(0, _downloadTotal - check.Bad.Sum(pin => pin.Size));
                Interlocked.Exchange(ref _downloadedCounter, 0);
                InstallStage = InstallStage.Downloading;

                var failed = await verifier.RepairAsync(check.Bad, new Progress<(int Done, int Total)>(p =>
                    StatusMessage = App.GetText("Text.Server.RepairingGameFiles", p.Done, p.Total)),
                    token, bytes => Interlocked.Add(ref _downloadedCounter, bytes));

                if (failed.Count > 0)
                {
                    _logger.Error("Couldn't repair: {Files}.", string.Join(", ", failed.Select(pin => pin.Path)));

                    // Shown by the action bar's "Show details", rather than at once: the bar already says what happened.
                    _failureDetails = App.GetText("Text.Server.RepairFailed", failed.Count, string.Join(Environment.NewLine, failed.Take(10).Select(pin => pin.Path)));

                    // "Stopped at" counts only what is in place: every file was tried, and these didn't land.
                    _downloadBase = Math.Max(0, _downloadTotal - failed.Sum(pin => pin.Size));
                    Interlocked.Exchange(ref _downloadedCounter, 0);
                    EndProgress(InstallStage.Failed);

                    return false;
                }
            }

            // Mods and precache can't be paused; they're quick next to the download.
            InstallStage = InstallStage.Preparing;
            _pause = null;

            // Evergrove's client additions, made from the files just verified. The game runs without them if they fail.
            if (!ClientMods.TryApply(ClientDirectory, ClientPinSet.Official, out var modError))
            {
                _logger.Warn("Couldn't apply the client mods: {Error}", modError);

                App.AddNotification(App.GetText("Text.Server.ModsFailed", modError), false);
            }

            await PrecacheAsync();

            EndProgress(InstallStage.Preparing);

            return true;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            _logger.Info("The game file download for '{Name}' was paused.", Info.Name);

            EndProgress(InstallStage.Paused);

            return false;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Checking the client in {Directory} failed.", ClientDirectory);

            App.AddNotification(App.GetText("Text.Server.CheckFailed"), true);

            EndProgress(null);

            return false;
        }
        finally
        {
            _pause = null;
            IsDownloading = false;
        }
    }

    /// <summary>
    /// Puts the files the game loads on the spot into its download cache (<see cref="AssetPrecache"/>). The game still
    /// starts if this fails; Mining and fishing are what suffer.
    /// </summary>
    private async Task PrecacheAsync()
    {
        var assetUrl = AssetPrecache.AssetUrlFor(Info.Url, Constants.DefaultServerUrl, Constants.DefaultAssetUrl);

        try
        {
            var outcome = await AssetPrecache.EnsureAsync(ClientDirectory, assetUrl, HttpHelper.PrecacheHttpClient,
                new Progress<(int Done, int Total)>(p =>
                    StatusMessage = App.GetText("Text.Server.PrecachingGameFiles", p.Done, p.Total)));

            if (outcome == PrecacheOutcome.Added)
                _logger.Info("Pre-cached the minigame and fishing files from {Url}.", assetUrl);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException or UnauthorizedAccessException)
        {
            _logger.Warn(ex, "Pre-caching from {Url} failed.", assetUrl);

            App.AddNotification(App.GetText("Text.Server.PrecacheFailed", ex.Message), false);
        }
    }

    /// <summary>
    /// Checks FreeRealms.exe against the pin (see <see cref="ClientPin"/>) and tells the player why it won't be
    /// started if it fails.
    /// </summary>
    public async Task<bool> CheckClientPinAsync()
    {
        var executablePath = Path.Combine(ClientDirectory, Constants.ClientExecutableName);

        var result = await ClientPin.CheckFileAsync(executablePath, Constants.ClientExecutableSha256);

        if (result == ClientPinResult.Match)
        {
            // The executable alone isn't enough: it loads DLLs and plugins from its folder.
            var code = await CreateClientVerifier().CheckCodeAsync();

            if (code.IsClean)
                return true;

            _logger.Error("Not starting the game for server '{Name}': changed code {Bad}, unofficial code {Unknown}.", Info.Name,
                string.Join(", ", code.Bad.Select(pin => pin.Path)), string.Join(", ", code.UnknownCode));

            App.AddNotification(App.GetText("Text.Server.CodeCheckFailed"), true);

            return false;
        }

        _logger.Error("Not starting {Path} for server '{Name}': {Result}.", executablePath, Info.Name, result);

        App.AddNotification(result switch
        {
            ClientPinResult.Missing => App.GetText("Text.Server.ClientMissing", ClientDirectory),
            ClientPinResult.Mismatch => App.GetText("Text.Server.ClientPinMismatch", ClientDirectory),
            ClientPinResult.Unreadable => App.GetText("Text.Server.ClientPinUnreadable"),
            _ => App.GetText("Text.Server.ClientPinNotConfigured")
        }, true);

        return false;
    }

    /// <summary>
    /// Found is false when the player can't play: the error has been shown. The manifest is null when the server
    /// doesn't host the game files.
    /// </summary>
    private async Task<(bool Found, ClientManifest? Manifest)> GetClientManifestAsync()
    {
        if (string.IsNullOrEmpty(Info.Url))
            return (false, null);

        try
        {
            var result = await HttpHelper.GetClientManifestAsync(ClientBaseUrl);

            if (result.Result == ManifestResult.NotFound)
            {
                _logger.Info("{Url} has no client manifest; using the client folder as it is.", ClientBaseUrl);

                return (true, null);
            }

            if (result.Result != ManifestResult.Success || result.ClientManifest is null)
            {
                App.AddNotification($"""
                                     Failed to get client info.
                                     {result.Error}
                                     """, true);

                _logger.Error("Failed to get client manifest for: {Url}: {Error}.", ClientBaseUrl, result.Error);

                return (false, null);
            }

            return (true, result.ClientManifest);
        }
        catch (Exception ex)
        {
            App.AddNotification(ex is InsecureTransportException
                ? App.GetText("Text.WebApi.Insecure")
                : App.GetText("Text.WebApi.ServerDown"), true);

            _logger.Error(ex, "An exception was thrown while getting client info for: {Url}.", ClientBaseUrl);
        }

        return (false, null);
    }

    private async Task<bool> VerifyClientFilesAsync(ClientManifest clientManifest)
    {
        _logger.Info("Starting verifying client files for: {Name}.", Info.Name);

        List<LocalFile> filesToDownload;

        _refusedServerCode = false;

        try
        {
            filesToDownload = await GetFilesToDownloadAsync(clientManifest.RootFolder);
        }
        catch (InvalidDataException ex)
        {
            App.AddNotification(App.GetText("Text.Server.UnsafeClientManifest"), true);

            _logger.Error(ex, "Refusing the client manifest from {Url}.", ClientBaseUrl);

            return false;
        }

        if (_refusedServerCode)
            App.AddNotification(App.GetText("Text.Server.ServerCodeRefused"), true);

        if (filesToDownload.Count == 0)
        {
            _logger.Info("All client files are up to date.");
            return true;
        }

        IsDownloading = true;
        _refusedClientExecutable = false;

        var failedFiles = new ConcurrentBag<string>();

        try
        {
            var filesDownloaded = 0;

            // Choose between parallel and sequential download based on settings
            if (Settings.Instance.ParallelDownload)
            {
                var numParallelDownloads = Math.Max(2, Settings.Instance.DownloadThreads);

                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = numParallelDownloads
                };

                var servicePool = new ConcurrentBag<DownloadService>();

                for (var i = 0; i < numParallelDownloads; i++)
                    servicePool.Add(new DownloadService(CreateDownloadConfiguration()));

                try
                {
                    await Parallel.ForEachAsync(filesToDownload, parallelOptions, async (file, ct) =>
                    {
                        servicePool.TryTake(out var downloadService); // guaranteed non-null

                        try
                        {
                            if (!await DownloadFileAsync(downloadService!, file.Path, file.Name))
                                failedFiles.Add(file.Name);
                        }
                        finally
                        {
                            servicePool.Add(downloadService!);
                        }

                        filesDownloaded = Interlocked.Increment(ref filesDownloaded);

                        StatusMessage = App.GetText("Text.Server.PreparingGameFiles", filesDownloaded, filesToDownload.Count);
                    });
                }
                finally
                {
                    foreach (var downloadService in servicePool)
                        downloadService.Dispose();
                }
            }
            else
            {
                using var downloadService = new DownloadService(CreateDownloadConfiguration());

                foreach (var file in filesToDownload)
                {
                    if (!await DownloadFileAsync(downloadService, file.Path, file.Name))
                        failedFiles.Add(file.Name);

                    filesDownloaded++;

                    StatusMessage = App.GetText("Text.Server.PreparingGameFiles", filesDownloaded, filesToDownload.Count);
                }
            }
        }
        finally
        {
            IsDownloading = false;
        }

        // Report any files that failed to download
        if (!failedFiles.IsEmpty)
        {
            var message = new StringBuilder();

            message.AppendLine($"Failed to download {failedFiles.Count} file(s):");
            message.AppendLine(string.Join("\n", failedFiles.Take(10)));

            if (failedFiles.Count > 10)
                message.AppendLine($"...And {failedFiles.Count - 10} more.");

            App.AddNotification(message.ToString(), true);
        }

        if (_refusedClientExecutable)
        {
            App.AddNotification(App.GetText(ClientPin.IsValidHash(Constants.ClientExecutableSha256)
                ? "Text.Server.ClientPinDownloadRefused"
                : "Text.Server.ClientPinNotConfigured"), true);
        }

        _logger.Info("Finished verifying client files for: {Name}.", Info.Name);

        return failedFiles.IsEmpty;
    }

    private static DownloadConfiguration CreateDownloadConfiguration() => new()
    {
        CustomHttpClientFactory = () => HttpHelper.DownloadHttpClient,
        MaxTryAgainOnFailure = 5,

        // Parallelism happens per-file
        ChunkCount = 1,
        ParallelDownload = false,
    };

    private async Task<bool> DownloadFileAsync(DownloadService downloadService, string path, string fileName)
    {
        if (string.IsNullOrEmpty(Info.Url))
            return false;

        var downloadFilePath = Path.Combine(path, fileName);

        try
        {
            if (!PathHelper.TryGetPathInside(ClientDirectory, path, fileName, out var filePath))
            {
                _logger.Error("Refusing to write outside the client folder: {Path}.", downloadFilePath);
                return false;
            }

            var clientFileUri = UriHelper.JoinUriPaths(ClientBaseUrl, "client", path, fileName);

            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

            await using var fileStream = await downloadService.DownloadFileTaskAsync(clientFileUri);

            if (fileStream is null || fileStream.Length == 0)
            {
                _logger.Error("Failed to get client file or received empty stream: {Path}.", downloadFilePath);
                return false;
            }

            if (!await ClientPin.TrySaveClientFileAsync(ClientDirectory, filePath, fileStream, Constants.ClientExecutableSha256))
            {
                _logger.Error("Refusing {Path} from {Url}: it fails the client pin.", downloadFilePath, clientFileUri);

                _refusedClientExecutable = true;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Error downloading: {Path}.", downloadFilePath);

            return false;
        }
    }

    private async Task<List<LocalFile>> GetFilesToDownloadAsync(ClientFolder rootFolder, string path = "")
    {
        var results = new List<LocalFile>();

        // Recurse into subfolders
        foreach (var folder in rootFolder.Folders)
        {
            if (!PathHelper.TryGetPathInside(ClientDirectory, path, folder.Name, out _))
                throw new InvalidDataException($"Client manifest folder '{Path.Combine(path, folder.Name)}' is outside the client folder.");

            var folderPath = Path.Combine(path, folder.Name);

            var folderResults = await GetFilesToDownloadAsync(folder, folderPath);

            results.AddRange(folderResults);
        }

        // Check files in the current folder
        foreach (var file in rootFolder.Files)
        {
            if (!PathHelper.TryGetPathInside(ClientDirectory, path, file.Name, out var filePath))
                throw new InvalidDataException($"Client manifest file '{Path.Combine(path, file.Name)}' is outside the client folder.");

            var relativePath = Path.Combine(path, file.Name);

            // The official files are checked and repaired against the pins, never from a server.
            if (ClientPinSet.Official.TryGet(relativePath, out _))
                continue;

            // A server may add data files, never code: the game would load it.
            if (ClientCodeFiles.IsCode(file.Name))
            {
                _logger.Error("Refusing {Path} from the server's client manifest: servers can't add code files.", relativePath);

                _refusedServerCode = true;
                continue;
            }

            if (await ClientPin.IsPinnedClientInPlaceAsync(ClientDirectory, filePath, Constants.ClientExecutableSha256))
                continue;

            if (File.Exists(filePath))
            {
                try
                {
                    await using var readStream = File.OpenRead(filePath);

                    // First, check if file size matches. This is a quick check before hashing.
                    if (file.Size == readStream.Length)
                    {
                        var hash = await Task.Run(() => XXHash.Hash64(readStream));

                        // If hash also matches, the file is valid.
                        if (file.Hash == hash)
                            continue;
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Could not verify hash for file: {Path}.", filePath);
                }
            }

            // If file doesn't exist, or size/hash mismatch, add it for download.
            results.Add(new LocalFile
            {
                Path = path,
                Name = file.Name
            });
        }

        return results;
    }
}