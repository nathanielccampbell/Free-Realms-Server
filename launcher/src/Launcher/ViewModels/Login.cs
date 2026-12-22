using System;
using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Launcher.Helpers;
using Launcher.Models;

using NLog;

namespace Launcher.ViewModels;

public partial class Login : Popup
{
    private readonly Server _server;
    private readonly Logger _logger = LogManager.GetCurrentClassLogger();

    [ObservableProperty]
    private string? warning;

    [Required]
    [ObservableProperty]
    [NotifyDataErrorInfo]
    private string username = string.Empty;

    // Held in memory only, for this one request. The launcher never stores a password.
    [Required]
    [ObservableProperty]
    [NotifyDataErrorInfo]
    private string password = string.Empty;

    [ObservableProperty]
    private string statusMessage = string.Empty;

    [ObservableProperty]
    private bool rememberUsername;

    // "Sign out my other PCs": ends every other sign-in of the account. Off unless the player asks, every time.
    [ObservableProperty]
    private bool signOutOthers;

    /// <summary>A line above the fields saying why the dialog opened, such as "Your sign-in on this PC ended".</summary>
    public string? Notice { get; }

    public bool AutoFocusUsername => string.IsNullOrEmpty(Username);
    public bool AutoFocusPassword => !string.IsNullOrEmpty(Username) && string.IsNullOrEmpty(Password);

    public override string Title => App.GetText("Text.Lodge.SignIn");

    /// <summary>Which server this password goes to, by name and by the address it is sent to.</summary>
    public override string? Subtitle => App.GetText("Text.Lodge.SignIn.Subtitle", SignInTarget.Describe(_server.Info.Name, _server.Info.WebApiUrl));

    /// <param name="notice">Why the dialog opened, when it isn't the player's own sign-in.</param>
    /// <param name="usernameHint">Filled in when the player didn't ask to have their name remembered.</param>
    public Login(Server server, string? notice = null, string? usernameHint = null)
    {
        _server = server;

        Notice = notice;

        AddSecureWarning();

        RememberUsername = _server.Info.RememberUsername;
        Username = RememberUsername ? _server.Info.Username ?? string.Empty : usernameHint ?? string.Empty;
    }

    // Handles changes to the "Remember Username" checkbox
    partial void OnRememberUsernameChanged(bool value)
    {
        _server.Info.RememberUsername = value;

        if (!value)
            _server.Info.Username = null;

        Settings.Instance.Save();
        _server.NotifyAccountChanged();
    }

    [RelayCommand]
    public void Register()
    {
        App.ShowPopup(new Register(_server, fromSignIn: true));
    }

    public override async Task<bool> ProcessAsync()
    {
        ProgressDescription = App.GetText("Text.Login.Loading");

        // Read once: the token this sign-in brings is bound to the address it was asked of, even if a manifest refresh
        // rewrites the server's address while the request is on its way.
        var issuingUrl = _server.Info.WebApiUrl;

        // No redirects for anything that carries the password or a token.
        using var loginClient = HttpHelper.CreateWebApiHttpClient();
        using var tokenClient = HttpHelper.CreateWebApiHttpClient();

        var attempt = await SignInFlow.LoginAndBindAsync(loginClient, tokenClient, _server.Account, issuingUrl,
            () => _server.Info.WebApiUrl, Username, Password, SignOutOthers);

        var result = attempt.Result;

        if (attempt.Outcome == SignInOutcome.Failed)
        {
            _logger.Warn("Login failed for server '{Name}': {Status} (HTTP {HttpStatus}).", _server.Info.Name, result.Status, (int?)result.HttpStatus);

            App.AddNotification(WebApiMessages.Describe(result, isLogin: true), true);

            if (result.Status == WebApiStatus.WrongCredentials)
                Password = string.Empty;

            return false;
        }

        Password = string.Empty;

        if (attempt.Outcome == SignInOutcome.AddressChanged || attempt.Login is not { } login)
        {
            _logger.Warn("The sign-in address of server '{Name}' changed during the sign-in: no sign-in kept.", _server.Info.Name);

            App.AddNotification(App.GetText("Text.Session.AddressChanged"), true);

            return false;
        }

        // The sign-in is final from here, so the sidebar says so even if the game then fails to start.
        SaveRememberedUsername(_server.Account.Username ?? Username);

        await _server.LaunchClientAsync(login.SessionId, login.LaunchArguments);

        return true;
    }

    private void AddSecureWarning()
    {
        if (!TransportPolicy.IsAllowed(_server.Info.WebApiUrl))
            Warning = App.GetText("Text.WebApi.Insecure");
        else if (Uri.TryCreate(_server.Info.WebApiUrl, UriKind.Absolute, out var webApiUrl) && webApiUrl.Scheme != Uri.UriSchemeHttps)
            Warning = App.GetText("Text.Server.LocalHttpWarning");
    }

    private void SaveRememberedUsername(string username)
    {
        _server.Info.Username = RememberUsername && !string.IsNullOrEmpty(username) ? username : null;

        Settings.Instance.Save();
        _server.NotifyAccountChanged();
    }
}