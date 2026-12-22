using System;

namespace Launcher.Helpers;

/// <summary>
/// How a dialog that sends a password says where it sends it: the server's name and, since the name is the server's own
/// to choose, the host of its sign-in address. A server can call itself anything; it can't choose what its address is.
/// </summary>
public static class SignInTarget
{
    public static string Describe(string? serverName, string? webApiUrl)
    {
        var name = string.IsNullOrWhiteSpace(serverName) ? "?" : serverName.Trim();

        return Uri.TryCreate(webApiUrl, UriKind.Absolute, out var address) && !string.IsNullOrEmpty(address.Host)
            ? $"{name} ({address.IdnHost})"
            : name;
    }
}
