using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Launcher.Models;

namespace Launcher.Helpers;

/// <summary>How <see cref="SignInFlow.LoginAndBindAsync"/> ended.</summary>
public enum SignInOutcome
{
    /// <summary>The server said no (or couldn't be reached). Nothing is held; <see cref="SignInResult.Result"/> says why.</summary>
    Failed,

    /// <summary>
    /// The password sign-in worked: start the game with <see cref="SignInResult.Login"/>. A token the server issued is
    /// held in the <see cref="AccountSession"/> when it is safe to hold one.
    /// </summary>
    SignedIn,

    /// <summary>
    /// The server's sign-in address changed while the request was on its way, so the token it issued is not held (it was
    /// sent back to be cancelled at the address that issued it) and the game is not started.
    /// </summary>
    AddressChanged
}

public sealed class SignInResult
{
    public required SignInOutcome Outcome { get; init; }

    /// <summary>What the server answered to the sign-in.</summary>
    public required WebApiResult Result { get; init; }

    /// <summary>The session for the game, for <see cref="SignInOutcome.SignedIn"/>.</summary>
    public LoginResponse? Login { get; init; }
}

/// <summary>
/// The "sign in, then bind the token to the address" step, apart from the sign-in dialog so it can be tested without a
/// window. The address is read once, before the request: the token is bound to the address that was asked, never to
/// whatever the manifest says by the time the answer arrives (a manifest refresh can rewrite it meanwhile).
/// </summary>
public static class SignInFlow
{
    /// <param name="loginClient">Carries the password.</param>
    /// <param name="tokenClient">Carries a device token (sign-outs): no redirects.</param>
    /// <param name="issuingUrl">The sign-in address, captured once by the caller before anything is sent.</param>
    /// <param name="currentUrl">The server's sign-in address now, read after the answer arrived.</param>
    public static async Task<SignInResult> LoginAndBindAsync(
        HttpClient loginClient,
        HttpClient tokenClient,
        AccountSession account,
        string issuingUrl,
        Func<string> currentUrl,
        string username,
        string password,
        bool signOutOthers,
        CancellationToken cancellationToken = default)
    {
        // Asks for a device token too, kept in memory so the next Plays need no password. A server that doesn't give
        // one (a stock server, or one with device tokens off) is signed in to for this launch only, as before.
        var result = await WebApiClient.LoginAsync(loginClient, issuingUrl, username, password,
            device: WebApiClient.MemoryDevice, signOutOthers: signOutOthers, cancellationToken: cancellationToken);

        if (result.Status != WebApiStatus.Ok || result.Login is not { } login)
            return new SignInResult { Outcome = SignInOutcome.Failed, Result = result };

        if (!AccountSession.SameOrigin(issuingUrl, currentUrl()))
        {
            // Not kept, and not bound to the new address either: cancelled where it came from.
            if (login.DeviceToken is { } token && WebApiClient.IsValidDeviceToken(token))
                await new PendingLogout(issuingUrl, token).SendAsync(tokenClient, cancellationToken);

            return new SignInResult { Outcome = SignInOutcome.AddressChanged, Result = result };
        }

        // The sign-in is final from here. A token that isn't held (no token, or an address it must not be kept for) leaves
        // the one-shot behaviour: the game starts, the password is asked again at the next Play.
        account.SignIn(issuingUrl, username, login, out var declined);

        if (declined is not null)
            await declined.SendAsync(tokenClient, cancellationToken);

        return new SignInResult { Outcome = SignInOutcome.SignedIn, Result = result, Login = login };
    }
}
