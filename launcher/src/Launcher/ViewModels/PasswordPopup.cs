using System;
using System.Diagnostics.CodeAnalysis;

using CommunityToolkit.Mvvm.ComponentModel;

using Launcher.Helpers;
using Launcher.Models;

namespace Launcher.ViewModels;

/// <summary>
/// A dialog that sends a password to a server: Sign in, Create an account and Change password. The line under its title
/// names the server and the host the password goes to, and it goes nowhere else: a manifest refresh can change the
/// server's address while the dialog is open, and then the player sees the new one before anything is sent to it.
/// </summary>
public abstract partial class PasswordPopup : Popup
{
    private readonly ServerInfo _info;

    /// <summary>The address the dialog shows, and the only one it sends to.</summary>
    protected string WebApiUrl { get; private set; }

    /// <summary>The server and the host of <see cref="WebApiUrl"/>, for the line under the title.</summary>
    internal string Target { get; private set; }

    /// <summary>A line above the fields: the address isn't HTTPS, or has just changed.</summary>
    [ObservableProperty]
    private string? warning;

    protected PasswordPopup(ServerInfo info)
    {
        _info = info;

        ShowAddress();
    }

    // Not through App.GetText, so this can be checked without the app running (Launcher.Tests).
    internal const string AddressChanged = "This server's sign-in address just changed, so nothing was sent. Check the new one above, then try again.";

    /// <summary>Also refuses, once, when the server's address is no longer the one shown: it is from then on.</summary>
    public override bool Validate()
    {
        if (!base.Validate())
            return false;

        if (string.Equals(_info.WebApiUrl, WebApiUrl, StringComparison.Ordinal))
            return true;

        ShowAddress();

        Warning = Warning is null ? AddressChanged : $"{AddressChanged}\n{Warning}";

        return false;
    }

    [MemberNotNull(nameof(WebApiUrl), nameof(Target))]
    private void ShowAddress()
    {
        WebApiUrl = _info.WebApiUrl;
        Target = SignInTarget.Describe(_info.Name, WebApiUrl);

        OnPropertyChanged(nameof(Subtitle));

        if (!TransportPolicy.IsAllowed(WebApiUrl))
            Warning = App.GetText("Text.WebApi.Insecure");
        else if (Uri.TryCreate(WebApiUrl, UriKind.Absolute, out var webApiUrl) && webApiUrl.Scheme != Uri.UriSchemeHttps)
            Warning = App.GetText("Text.Server.LocalHttpWarning");
        else
            Warning = null;
    }
}
