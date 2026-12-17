using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Launcher.Models;

namespace Launcher.Helpers;

/// <summary>What <see cref="AccountSession.TradeAsync"/> came back with.</summary>
public enum SessionOutcome
{
    /// <summary>A game session was issued: launch the game.</summary>
    Ready,

    /// <summary>There is no token (never signed in, signed out, or dropped meanwhile). Nothing was sent.</summary>
    NotSignedIn,

    /// <summary>The server refused the token (or the wait it asked for is too long). The token is gone: ask for the password.</summary>
    SignInEnded,

    /// <summary>The server's sign-in address is not the one that issued the token. The token is gone and was not sent anywhere.</summary>
    AddressChanged,

    /// <summary>The account is banned. The token is gone.</summary>
    Banned,

    /// <summary>The server asked for a short wait. The token is kept; the player may press Play again.</summary>
    TryLater,

    /// <summary>The server is down or answered something unexpected. The token is kept.</summary>
    Failed,

    /// <summary>A trade is already running; this one sent nothing.</summary>
    Busy
}

/// <summary>A game session for the client. Single use, five minutes (docs/webapi.md).</summary>
public sealed record GameSession(string SessionId, string? LaunchArguments)
{
    public override string ToString() => nameof(GameSession);
}

public sealed class SessionTrade
{
    public required SessionOutcome Outcome { get; init; }

    /// <summary>Set when <see cref="Outcome"/> is <see cref="SessionOutcome.Ready"/>.</summary>
    public GameSession? Session { get; init; }

    /// <summary>For <see cref="SessionOutcome.Failed"/>: what to tell the player (see <c>WebApiMessages.Describe</c>).</summary>
    public WebApiResult? Result { get; init; }

    /// <summary>For <see cref="SessionOutcome.TryLater"/>.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>
/// What a server's launcher card knows about who is signed in: the account name, the device token the server issued
/// at the password sign-in, and the address that issued it. All of it lives in memory only, and the token is forgotten
/// when the player signs out, the server refuses it, its address changes, or the launcher closes
/// (project-notes/launcher-saved-login-tasks.md, task B).
/// </summary>
/// <remarks>
/// The token is a credential. Nothing here puts it in a log line, an exception message or <see cref="ToString"/>, and
/// it is only ever sent in a JSON body (<see cref="WebApiClient"/>), to the origin that issued it, every time that is
/// re-checked: <c>WebApiUrl</c> comes from the server's manifest and is rewritten on every refresh, so a rewritten
/// manifest must not be able to collect tokens. The token is never sent by two requests at once.
/// </remarks>
public sealed class AccountSession
{
    /// <summary>A wait the player can sit out. A longer one (the server limits how often a PC may trade) asks for the password instead.</summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();

    private string? _token;
    private string? _issuerUrl;
    private string? _issuerOrigin;

    // Bumped whenever the token is dropped, so a trade that finishes after a sign-out can't bring the account back.
    private int _generation;

    // 1 while a trade is on the wire: the one place a token is sent, so it is never sent twice at once.
    private int _trading;

    /// <summary>The account name, while signed in.</summary>
    public string? Username { get; private set; }

    /// <summary>The name of the account that was signed in last, kept after it ends so a sign-in dialog can fill it in.</summary>
    public string? LastUsername { get; private set; }

    public bool IsSignedIn
    {
        get
        {
            lock (_lock)
                return _token is not null;
        }
    }

    public override string ToString() => nameof(AccountSession);

    /// <summary>
    /// Keeps what a password sign-in returned. False (and nothing kept) when the server sent no usable token, which is a
    /// server without device tokens: the player then signs in at every Play, as before.
    /// </summary>
    /// <param name="webApiUrl">The address the sign-in was sent to.</param>
    /// <param name="typedUsername">What the player typed, used when the server sent no (valid) name.</param>
    public bool SignIn(string webApiUrl, string typedUsername, LoginResponse login)
    {
        var origin = OriginOf(webApiUrl);

        lock (_lock)
        {
            Clear();

            // Only a token that is safe to hold: HTTPS, or plain HTTP on this PC or the local network (a test server).
            if (login.DeviceToken is not { } token || !WebApiClient.IsValidDeviceToken(token) || origin is null || !TransportPolicy.IsAllowed(webApiUrl))
                return false;

            _token = token;
            _issuerUrl = webApiUrl;
            _issuerOrigin = origin;
            Username = LastUsername = WebApiClient.IsValidAccountName(login.Username) ? login.Username : typedUsername;

            return true;
        }
    }

    /// <summary>
    /// True when <paramref name="currentWebApiUrl"/> is still the origin (scheme, host and port) that issued the token,
    /// and the transport policy allows it. Cheap, and sends nothing.
    /// </summary>
    public bool IsBoundTo(string currentWebApiUrl)
    {
        lock (_lock)
            return IsBoundToCore(currentWebApiUrl);
    }

    /// <summary>
    /// Drops the token if <paramref name="currentWebApiUrl"/> is not the address that issued it, and says so. Called when
    /// the manifest is refreshed, so the sidebar doesn't keep saying "signed in" for an address the token won't go to.
    /// </summary>
    public bool DropIfAddressChanged(string currentWebApiUrl)
    {
        lock (_lock)
        {
            if (_token is null || IsBoundToCore(currentWebApiUrl))
                return false;

            Clear();

            return true;
        }
    }

    /// <summary>
    /// Play with a token: trades it for a game session and the next token. Call it from inside Play's single-run guard.
    /// </summary>
    public async Task<SessionTrade> TradeAsync(HttpClient httpClient, string currentWebApiUrl, CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _trading, 1, 0) != 0)
            return new SessionTrade { Outcome = SessionOutcome.Busy };

        try
        {
            string token;
            int generation;

            lock (_lock)
            {
                if (_token is null)
                    return new SessionTrade { Outcome = SessionOutcome.NotSignedIn };

                if (!IsBoundToCore(currentWebApiUrl))
                {
                    Clear();

                    return new SessionTrade { Outcome = SessionOutcome.AddressChanged };
                }

                token = _token;
                generation = _generation;
            }

            var result = await WebApiClient.SessionAsync(httpClient, currentWebApiUrl, token, cancellationToken);

            switch (result.Status)
            {
                case WebApiStatus.Ok when result.Login is { } login:
                    return await AcceptAsync(httpClient, currentWebApiUrl, generation, login, cancellationToken);

                case WebApiStatus.SignInEnded:
                    DropIf(generation);

                    return new SessionTrade { Outcome = SessionOutcome.SignInEnded, Result = result };

                case WebApiStatus.Banned:
                    DropIf(generation);

                    return new SessionTrade { Outcome = SessionOutcome.Banned, Result = result };

                case WebApiStatus.TooManyAttempts when result.RetryAfter is not { } wait || wait <= MaxWait:
                    return new SessionTrade { Outcome = SessionOutcome.TryLater, Result = result, RetryAfter = result.RetryAfter };

                case WebApiStatus.TooManyAttempts:
                    // This PC traded too often lately and has to wait for days. The password works at once.
                    DropIf(generation);

                    return new SessionTrade { Outcome = SessionOutcome.SignInEnded, Result = result };

                default:
                    // Server down, a lost answer (the old token works again for a minute), or something unexpected.
                    return new SessionTrade { Outcome = SessionOutcome.Failed, Result = result };
            }
        }
        finally
        {
            Volatile.Write(ref _trading, 0);
        }
    }

    private async Task<SessionTrade> AcceptAsync(HttpClient httpClient, string url, int generation, LoginResponse login, CancellationToken cancellationToken)
    {
        bool stillSignedIn;

        lock (_lock)
        {
            stillSignedIn = _generation == generation;

            if (stillSignedIn)
            {
                // The new token replaces the old one, which no longer works. Without a usable one the player is
                // signed out afterwards (a server that sends junk is treated as one without device tokens), but
                // this launch still goes ahead: the session is good.
                if (WebApiClient.IsValidDeviceToken(login.DeviceToken))
                {
                    _token = login.DeviceToken;

                    if (WebApiClient.IsValidAccountName(login.Username))
                        Username = LastUsername = login.Username;
                }
                else
                {
                    Clear();
                }
            }
        }

        if (!stillSignedIn)
        {
            // Signed out while the answer was on its way: don't start the game, and don't leave the new token behind.
            if (login.DeviceToken is { } orphan && WebApiClient.IsValidDeviceToken(orphan))
                await new PendingLogout(url, orphan).SendAsync(httpClient, cancellationToken);

            return new SessionTrade { Outcome = SessionOutcome.NotSignedIn };
        }

        return new SessionTrade { Outcome = SessionOutcome.Ready, Session = new GameSession(login.SessionId, login.LaunchArguments) };
    }

    private void DropIf(int generation)
    {
        lock (_lock)
        {
            if (_generation == generation)
                Clear();
        }
    }

    /// <summary>
    /// Forgets the account at once and returns what must be told to the server to sign this PC out there, or null when
    /// there is nothing to send: not signed in, the address changed (the token is not sent anywhere else), or a trade is
    /// on the wire (it signs out the token it receives, instead of this one being sent twice).
    /// </summary>
    public PendingLogout? Detach(string currentWebApiUrl)
    {
        lock (_lock)
        {
            var token = _token;
            var url = _issuerUrl;
            var send = token is not null && url is not null && IsBoundToCore(currentWebApiUrl) && Volatile.Read(ref _trading) == 0;

            Clear();

            return send ? new PendingLogout(url!, token!) : null;
        }
    }

    // Callers hold _lock.
    private bool IsBoundToCore(string currentWebApiUrl)
        => _token is not null
           && _issuerOrigin is not null
           && OriginOf(currentWebApiUrl) == _issuerOrigin
           && TransportPolicy.IsAllowed(currentWebApiUrl);

    // Callers hold _lock.
    private void Clear()
    {
        _token = null;
        _issuerUrl = null;
        _issuerOrigin = null;
        Username = null;
        _generation++;
    }

    /// <summary>"scheme://host:port", lower case with the port always spelled out, or null for anything but http(s).</summary>
    internal static string? OriginOf(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return null;

        return $"{uri.Scheme}://{uri.IdnHost.ToLowerInvariant()}:{uri.Port}";
    }
}

/// <summary>A sign-out the server hasn't been told about yet. Holds the token, so it never prints it.</summary>
public sealed class PendingLogout
{
    private readonly string _url;
    private readonly string _token;

    internal PendingLogout(string url, string token)
    {
        _url = url;
        _token = token;
    }

    public override string ToString() => nameof(PendingLogout);

    /// <summary>Best effort: the token is already forgotten here, and a token that can't be cancelled expires by itself.</summary>
    public async Task<bool> SendAsync(HttpClient httpClient, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await WebApiClient.LogoutAsync(httpClient, _url, _token, cancellationToken);

            return result.Status == WebApiStatus.Ok;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}