using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Launcher.Helpers;

namespace Launcher.ViewModels;

/// <summary>Where the game files for a server stand, as the action bar shows it.</summary>
public enum InstallStage
{
    /// <summary>Not looked at yet.</summary>
    Unknown,
    NotInstalled,
    /// <summary>Hashing the files against the official pins.</summary>
    Checking,
    /// <summary>Downloading from the official client. Pausable.</summary>
    Downloading,
    /// <summary>Mods, pre-caching, the server's own files and the pin check: quick, not pausable.</summary>
    Preparing,
    Paused,
    Failed,
    /// <summary>Every pinned file is there with the right size. Play still checks the contents.</summary>
    Ready,
}

/// <summary>The action bar's main button.</summary>
public enum PrimaryAction
{
    None,
    Install,
    Pause,
    Resume,
    Retry,
    Play,
}

/// <summary>The link at the end of the action bar's detail line.</summary>
public enum DetailLink
{
    None,
    UseExistingFolder,
    ShowDetails,
    OpenFolder,
    Discord,
}

/// <summary>
/// The action bar (launcher_redesign/HANDOFF.md section 6): install state, server status and the main button. The bar
/// reads only the properties below; <see cref="UpdateActionBar"/> works them out from the install stage and the status.
/// </summary>
public partial class Server
{
    private const double Mebibyte = 1024 * 1024;

    // Progress counters: written by the download threads (bytes) or the check's progress callback, and copied to the
    // bar at most four times a second by _progressTimer, so the numbers don't flicker.
    private long _downloadedCounter;
    private long _downloadTotal;
    private long _downloadBase;
    private int _checkDone;
    private int _checkTotal;
    private DispatcherTimer? _progressTimer;

    private CancellationTokenSource? _pause;
    private string? _failureDetails;
    private ClientSurvey? _survey;

    [ObservableProperty]
    private InstallStage installStage = InstallStage.Unknown;

    [ObservableProperty]
    private bool isUnsupported;

    [ObservableProperty]
    private string actionHeadline = string.Empty;

    /// <summary>The headline's second part, in muted tabular numbers: "408 of 852 MB".</summary>
    [ObservableProperty]
    private string actionHeadlineNumbers = string.Empty;

    [ObservableProperty]
    private string actionDetail = string.Empty;

    [ObservableProperty]
    private string actionLinkText = string.Empty;

    [ObservableProperty]
    private bool showWarningIcon;

    [ObservableProperty]
    private bool showProgress;

    [ObservableProperty]
    private double progressValue;

    [ObservableProperty]
    private double progressMaximum = 1;

    [ObservableProperty]
    private string primaryLabel = string.Empty;

    [ObservableProperty]
    private bool primaryIsOutline;

    [ObservableProperty]
    private bool primaryEnabled;

    [ObservableProperty]
    private bool showPrimary;

    private PrimaryAction _primary;
    private DetailLink _link;

    public bool HasActionDetail => !string.IsNullOrEmpty(ActionDetail);
    public bool HasActionLink => !string.IsNullOrEmpty(ActionLinkText);
    public bool HasActionSeparator => HasActionDetail && HasActionLink;

    partial void OnActionDetailChanged(string value)
    {
        OnPropertyChanged(nameof(HasActionDetail));
        OnPropertyChanged(nameof(HasActionSeparator));
    }

    partial void OnActionLinkTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasActionLink));
        OnPropertyChanged(nameof(HasActionSeparator));
    }

    // Anything the bar depends on.
    partial void OnInstallStageChanged(InstallStage value) => UpdateActionBar();
    partial void OnIsCheckingChanged(bool value) => UpdateActionBar();
    partial void OnIsOnlineChanged(bool value) => UpdateActionBar();
    partial void OnIsLockedChanged(bool value) => UpdateActionBar();
    partial void OnIsEnabledChanged(bool value) => UpdateActionBar();
    partial void OnIsUnsupportedChanged(bool value) => UpdateActionBar();
    partial void OnProcessChanged(System.Diagnostics.Process? value) => UpdateActionBar();
    partial void OnStatusMessageChanged(string value)
    {
        if (InstallStage == InstallStage.Preparing)
            UpdateActionBar();
    }

    /// <summary>
    /// Looks at the game folder by file size (<see cref="ClientVerifier.Survey"/>) and sets Not installed or Ready.
    /// Leaves the stage alone while files are being checked or downloaded, and keeps Paused and Failed unless
    /// <paramref name="force"/> (the folder changed).
    /// </summary>
    public async Task RefreshInstallStateAsync(bool force = false)
    {
        if (IsDownloading)
            return;

        if (!force && InstallStage is InstallStage.Paused or InstallStage.Failed)
            return;

        ClientSurvey survey;
        try
        {
            var verifier = CreateClientVerifier();
            survey = await Task.Run(verifier.Survey);
        }
        catch (Exception ex)
        {
            _logger.Warn(ex, "Couldn't look at the game folder {Directory}.", ClientDirectory);
            return;
        }

        // A check or download may have started while the survey ran.
        if (IsDownloading)
            return;

        _survey = survey;
        InstallStage = survey.LooksComplete ? InstallStage.Ready : InstallStage.NotInstalled;

        // The same stage can still need new text (a different number of MB left).
        UpdateActionBar();
    }

    /// <summary>Install, Resume and Retry: the file check and download part of Play, without signing in.</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task InstallAsync()
    {
        if (IsDownloading || PlayCommand.IsRunning)
            return;

        _failureDetails = null;

        await EnsureOfficialClientAsync();

        if (InstallStage is not (InstallStage.Paused or InstallStage.Failed))
            await RefreshInstallStateAsync(force: true);
    }

    /// <summary>
    /// The Install options menu's "Remove server…": the confirm dialog (<see cref="DeleteServer"/>), which names the
    /// folder and size that get deleted. Refused while the files are being checked or downloaded.
    /// </summary>
    [RelayCommand]
    private void RemoveServer() => _main.DeleteServer();

    /// <summary>The main button. Never disabled by a running command, so Pause stays clickable during a download.</summary>
    [RelayCommand]
    private void PrimaryActionClicked()
    {
        switch (_primary)
        {
            case PrimaryAction.Install or PrimaryAction.Resume or PrimaryAction.Retry:
                if (InstallCommand.CanExecute(null))
                    _ = InstallCommand.ExecuteAsync(null);
                break;

            case PrimaryAction.Pause:
                _pause?.Cancel();
                break;

            case PrimaryAction.Play:
                if (PlayCommand.CanExecute(null))
                    _ = PlayCommand.ExecuteAsync(null);
                break;
        }
    }

    [RelayCommand]
    private async Task ActionLinkClickedAsync()
    {
        switch (_link)
        {
            case DetailLink.UseExistingFolder:
                await ChooseClientFolderCommand.ExecuteAsync(null);
                break;

            case DetailLink.OpenFolder:
                await OpenFolderCommand.ExecuteAsync(null);
                break;

            case DetailLink.ShowDetails:
                if (!string.IsNullOrEmpty(_failureDetails))
                    App.AddNotification(_failureDetails, true);
                break;

            case DetailLink.Discord:
                await App.GetWindow().Launcher.LaunchUriAsync(new Uri(Constants.DiscordUrl));
                break;
        }
    }

    private void BeginProgress(InstallStage stage)
    {
        _checkDone = 0;
        _checkTotal = 0;
        Interlocked.Exchange(ref _downloadedCounter, 0);
        _downloadTotal = 0;
        _downloadBase = 0;

        _progressTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => UpdateActionBar());
        _progressTimer.Start();

        InstallStage = stage;
    }

    /// <summary>Stops the progress timer. Paused and Failed stay on the bar; otherwise the folder is looked at again.</summary>
    private void EndProgress(InstallStage? final)
    {
        _progressTimer?.Stop();

        if (final is InstallStage.Paused or InstallStage.Failed)
        {
            InstallStage = final.Value;
            UpdateActionBar();
        }
        else if (final is null)
        {
            InstallStage = InstallStage.Unknown;
        }
    }

    // Whole MB; anything above zero shows as at least 1, so a small repair never reads "0 MB left to download".
    private static string Megabytes(long bytes)
        => (bytes > 0 ? Math.Max(1, Math.Round(bytes / Mebibyte)) : 0).ToString("N0", CultureInfo.CurrentCulture);

    /// <summary>Works out every action bar property from the install stage and the server status (HANDOFF section 6).</summary>
    private void UpdateActionBar()
    {
        var headline = string.Empty;
        var numbers = string.Empty;
        var detail = string.Empty;
        var link = DetailLink.None;
        var primary = PrimaryAction.None;
        var outline = false;
        var enabled = true;
        var warning = false;
        var progress = false;
        double value = 0, maximum = 1;

        // Bytes of the client in place: what was already there plus what this run downloaded.
        var downloaded = Math.Min(_downloadBase + Interlocked.Read(ref _downloadedCounter), _downloadTotal);

        switch (InstallStage)
        {
            case InstallStage.Unknown:
                headline = App.GetText("Text.Lodge.Looking");
                primary = PrimaryAction.Install;
                enabled = false;
                break;

            case InstallStage.NotInstalled:
                headline = App.GetText("Text.Lodge.NotInstalled");
                if (_survey is { } survey)
                {
                    detail = survey.IsEmpty
                        ? App.GetText("Text.Lodge.DownloadSize", Megabytes(survey.MissingBytes))
                        : App.GetText("Text.Lodge.DownloadLeft", Megabytes(survey.MissingBytes));
                }
                link = DetailLink.UseExistingFolder;
                primary = PrimaryAction.Install;
                break;

            case InstallStage.Checking:
                headline = App.GetText("Text.Lodge.Checking");
                numbers = _checkTotal > 0 ? App.GetText("Text.Lodge.FilesProgress", _checkDone, _checkTotal) : string.Empty;
                progress = true;
                value = _checkDone;
                maximum = Math.Max(1, _checkTotal);
                primary = PrimaryAction.Pause;
                outline = true;
                break;

            case InstallStage.Downloading:
                headline = App.GetText("Text.Lodge.Downloading");
                numbers = App.GetText("Text.Lodge.MegabytesProgress", Megabytes(downloaded), Megabytes(_downloadTotal));
                progress = true;
                value = downloaded;
                maximum = Math.Max(1, _downloadTotal);
                primary = PrimaryAction.Pause;
                outline = true;
                break;

            case InstallStage.Preparing:
                headline = App.GetText("Text.Lodge.Preparing");
                detail = StatusMessage;
                primary = PlayCommand.IsRunning ? PrimaryAction.Play : PrimaryAction.Install;
                enabled = false;
                break;

            case InstallStage.Paused:
                headline = App.GetText("Text.Lodge.Paused", Megabytes(downloaded), Megabytes(_downloadTotal));
                detail = App.GetText("Text.Lodge.Paused.Detail");
                primary = PrimaryAction.Resume;
                outline = true;
                break;

            case InstallStage.Failed:
                headline = App.GetText("Text.Lodge.Failed", Megabytes(downloaded), Megabytes(_downloadTotal));
                detail = App.GetText("Text.Lodge.Failed.Detail");
                link = DetailLink.ShowDetails;
                warning = true;
                primary = PrimaryAction.Retry;
                break;

            case InstallStage.Ready:
                primary = PrimaryAction.Play;

                if (Process is not null)
                {
                    headline = App.GetText("Text.Lodge.Running", Info.Name);
                    detail = App.GetText("Text.Lodge.Running.Detail");
                    enabled = false;
                }
                else if (IsChecking)
                {
                    headline = App.GetText("Text.Lodge.Ready");
                    detail = App.GetText("Text.Lodge.Ready.Checking", Info.Name);
                    enabled = false;
                }
                else if (IsUnsupported)
                {
                    headline = App.GetText("Text.Lodge.Unsupported", Info.Name);
                    detail = App.GetText("Text.Lodge.Unsupported.Detail");
                    enabled = false;
                }
                else if (IsOnline && IsEnabled)
                {
                    // Online and Locked both go on to sign in, as before; the server decides who gets in.
                    headline = App.GetText("Text.Lodge.Ready");
                    detail = App.GetText("Text.Lodge.Ready.Detail");
                    link = DetailLink.OpenFolder;
                }
                else
                {
                    // Offline doesn't block Install, only Play: the game files come from the official client.
                    headline = App.GetText("Text.Lodge.Offline", Info.Name);
                    detail = App.GetText("Text.Lodge.Offline.Detail");
                    link = IsDefaultServer ? DetailLink.Discord : DetailLink.None;
                    enabled = false;
                }
                break;
        }

        _primary = primary;
        _link = link;

        ActionHeadline = headline;
        ActionHeadlineNumbers = numbers;
        ActionDetail = detail;
        ActionLinkText = link switch
        {
            DetailLink.UseExistingFolder => App.GetText("Text.Lodge.UseExistingFolder"),
            DetailLink.ShowDetails => App.GetText("Text.Lodge.ShowDetails"),
            DetailLink.OpenFolder => App.GetText("Text.Lodge.OpenFolder"),
            DetailLink.Discord => App.GetText("Text.Lodge.Discord"),
            _ => string.Empty,
        };
        ShowWarningIcon = warning;
        ShowProgress = progress;
        ProgressMaximum = maximum;
        ProgressValue = value;
        ShowPrimary = primary != PrimaryAction.None;
        PrimaryLabel = primary switch
        {
            PrimaryAction.Install => App.GetText("Text.Lodge.Install"),
            PrimaryAction.Pause => App.GetText("Text.Lodge.Pause"),
            PrimaryAction.Resume => App.GetText("Text.Lodge.Resume"),
            PrimaryAction.Retry => App.GetText("Text.Lodge.Retry"),
            PrimaryAction.Play => App.GetText("Text.Server.Play"),
            _ => string.Empty,
        };
        PrimaryIsOutline = outline;
        PrimaryEnabled = enabled;
    }
}
