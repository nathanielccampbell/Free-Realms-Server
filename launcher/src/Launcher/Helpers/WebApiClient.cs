using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Launcher.Models;

namespace Launcher.Helpers;

public enum WebApiStatus
{
    Ok,
    Invalid,
    WrongCredentials,
    Banned,
    NameTaken,
    TooManyAttempts,
    ServerDown,

    /// <summary>
    /// <c>/session</c> refused the device token (401, or 404 when the server has turned device tokens off): it is
    /// unknown, expired, signed out or was reused. Not a failed login, and it doesn't count towards a lockout.
    /// </summary>
    SignInEnded,

    Insecure,
    Unexpected
}

public sealed class WebApiResult
{
    public required WebApiStatus Status { get; init; }

    /// <summary>Set on a successful login.</summary>
    public LoginResponse? Login { get; init; }

    /// <summary>From <c>Retry-After</c> on a 429.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Field errors from a 400.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>The HTTP status, when there was an answer.</summary>
    public HttpStatusCode? HttpStatus { get; init; }
}

/// <summary>Which WebAPI call an answer belongs to: the same status code means different things for each.</summary>
internal enum WebApiCall
{
    Register,
    Login,
    Session,
    Logout,
    Password
}

/// <summary>
/// Calls WebAPI's <c>/register</c>, <c>/login</c>, <c>/password</c>, <c>/session</c> and <c>/logout</c> as described in
/// docs/webapi.md ("Contract for the launcher"). Nothing here retries: WebAPI counts every failed login, and every wrong
/// old password, towards a lockout, and a device token must never be sent twice at once.
/// </summary>
public static class WebApiClient
{
    /// <summary>The <c>device</c> value for a token kept in memory until the launcher closes.</summary>
    public const string MemoryDevice = "memory";

    /// <summary>
    /// <paramref name="device"/> is <see cref="MemoryDevice"/> to ask for a device token as well; null asks for nothing
    /// and is answered exactly as before device tokens existed.
    /// </summary>
    public static Task<WebApiResult> LoginAsync(HttpClient httpClient, string webApiUrl, string username, string password,
        CancellationToken cancellationToken = default, string? device = null, bool signOutOthers = false)
        => PostAsync(httpClient, webApiUrl, "login", new LoginRequest { Username = username, Password = password, Device = device, SignOutOthers = signOutOthers }, WebApiCall.Login, cancellationToken);

    public static Task<WebApiResult> RegisterAsync(HttpClient httpClient, string webApiUrl, string username, string password, CancellationToken cancellationToken = default)
        => PostAsync(httpClient, webApiUrl, "register", new RegisterRequest { Username = username, Password = password }, WebApiCall.Register, cancellationToken);

    /// <summary>
    /// <c>POST /password</c>. Neither password is kept or logged here. The answer is <see cref="WebApiStatus.Ok"/> (204),
    /// <see cref="WebApiStatus.WrongCredentials"/> (the username or the old password is wrong), <see cref="WebApiStatus.Banned"/>,
    /// <see cref="WebApiStatus.Invalid"/> (the new password breaks a rule), <see cref="WebApiStatus.TooManyAttempts"/>
    /// or <see cref="WebApiStatus.ServerDown"/>.
    /// </summary>
    public static Task<WebApiResult> ChangePasswordAsync(HttpClient httpClient, string webApiUrl, string username, string oldPassword, string newPassword, CancellationToken cancellationToken = default)
        => PostAsync(httpClient, webApiUrl, "password", new ChangePasswordRequest { Username = username, OldPassword = oldPassword, NewPassword = newPassword }, WebApiCall.Password, cancellationToken);

    /// <summary>
    /// Trades a device token for a game session and a new token. The caller (<see cref="AccountSession"/>) has already
    /// checked that <paramref name="webApiUrl"/> is the address that issued the token.
    /// </summary>
    internal static Task<WebApiResult> SessionAsync(HttpClient httpClient, string webApiUrl, string deviceToken, CancellationToken cancellationToken = default)
        => PostAsync(httpClient, webApiUrl, "session", new DeviceTokenRequest { DeviceToken = deviceToken }, WebApiCall.Session, cancellationToken);

    /// <summary>Signs this PC out. The server always answers 200; the caller doesn't need the answer.</summary>
    internal static Task<WebApiResult> LogoutAsync(HttpClient httpClient, string webApiUrl, string deviceToken, CancellationToken cancellationToken = default)
        => PostAsync(httpClient, webApiUrl, "logout", new DeviceTokenRequest { DeviceToken = deviceToken }, WebApiCall.Logout, cancellationToken);

    /// <summary>A device token is at most 64 characters of <c>A-Z a-z 0-9 - _</c> (docs/webapi.md). Anything else is ignored.</summary>
    public static bool IsValidDeviceToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxDeviceTokenLength)
            return false;

        foreach (var c in token)
        {
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
                return false;
        }

        return true;
    }

    private const int MaxDeviceTokenLength = 64;

    /// <summary>
    /// The name the server says the account has. It is shown in the sidebar, so a hostile server doesn't get to put
    /// anything but a plain name there (the server allows <c>a-z A-Z 0-9 _ .</c>, 3 to 50 characters).
    /// </summary>
    public static bool IsValidAccountName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 50)
            return false;

        foreach (var c in name)
        {
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '.'))
                return false;
        }

        return true;
    }

    private static async Task<WebApiResult> PostAsync<T>(HttpClient httpClient, string webApiUrl, string path, T body, WebApiCall call, CancellationToken cancellationToken)
    {
        try
        {
            var uri = new Uri(UriHelper.JoinUriPaths(webApiUrl, path));

            using var response = await httpClient.PostAsJsonAsync(uri, body, cancellationToken);

            return await ReadAsync(response, call, DateTimeOffset.UtcNow, cancellationToken);
        }
        catch (InsecureTransportException)
        {
            return new WebApiResult { Status = WebApiStatus.Insecure };
        }
        catch (HttpRequestException)
        {
            return new WebApiResult { Status = WebApiStatus.ServerDown };
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient's timeout.
            return new WebApiResult { Status = WebApiStatus.ServerDown };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Any server a player adds answers these, and an answer can be malformed in ways no list here foresees
            // (an address that is no URL, a charset that doesn't exist). Whatever it is, it is an answer the
            // launcher can't use, never an exception for the dialog that asked.
            return new WebApiResult { Status = WebApiStatus.Unexpected };
        }
    }

    internal static async Task<WebApiResult> ReadAsync(HttpResponseMessage response, WebApiCall call, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var httpStatus = response.StatusCode;
        var isLogin = call == WebApiCall.Login;
        var isPasswordChange = call == WebApiCall.Password;

        switch (httpStatus)
        {
            case HttpStatusCode.OK when call is WebApiCall.Login or WebApiCall.Session:
                LoginResponse? login;

                try
                {
                    login = await response.Content.ReadFromJsonAsync<LoginResponse>(cancellationToken);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    login = null;
                }

                if (login is null || string.IsNullOrEmpty(login.SessionId))
                    return new WebApiResult { Status = WebApiStatus.Unexpected, HttpStatus = httpStatus };

                // What a server sends back is data: a token or a name that doesn't look right is treated as not sent,
                // so a server that sends junk is just one without device tokens.
                if (!IsValidDeviceToken(login.DeviceToken))
                    login.DeviceToken = null;

                if (!IsValidAccountName(login.Username))
                    login.Username = null;

                return new WebApiResult { Status = WebApiStatus.Ok, Login = login, HttpStatus = httpStatus };

            // A 200 from /password is not what this server sends; only the 204 means it was changed.
            case HttpStatusCode.OK when !isPasswordChange:
                return new WebApiResult { Status = WebApiStatus.Ok, HttpStatus = httpStatus };

            // The password was changed (and the account signed out everywhere); there is no body.
            case HttpStatusCode.NoContent when isPasswordChange:
                return new WebApiResult { Status = WebApiStatus.Ok, HttpStatus = httpStatus };

            case HttpStatusCode.BadRequest:
            case HttpStatusCode.RequestEntityTooLarge:
                return new WebApiResult
                {
                    Status = WebApiStatus.Invalid,
                    Errors = await ReadProblemErrorsAsync(response, cancellationToken),
                    HttpStatus = httpStatus
                };

            case HttpStatusCode.Unauthorized when isLogin || isPasswordChange:
                return new WebApiResult { Status = WebApiStatus.WrongCredentials, HttpStatus = httpStatus };

            // 401, or 404 (device tokens turned off on that server): the token is no good, but nobody typed a password.
            case HttpStatusCode.Unauthorized or HttpStatusCode.NotFound when call == WebApiCall.Session:
                return new WebApiResult { Status = WebApiStatus.SignInEnded, HttpStatus = httpStatus };

            case HttpStatusCode.Forbidden when call is WebApiCall.Login or WebApiCall.Session or WebApiCall.Password:
                return new WebApiResult { Status = WebApiStatus.Banned, HttpStatus = httpStatus };

            case HttpStatusCode.Conflict when call == WebApiCall.Register:
                return new WebApiResult { Status = WebApiStatus.NameTaken, HttpStatus = httpStatus };

            case HttpStatusCode.TooManyRequests:
                return new WebApiResult
                {
                    Status = WebApiStatus.TooManyAttempts,
                    RetryAfter = GetRetryAfter(response, now),
                    HttpStatus = httpStatus
                };

            case >= HttpStatusCode.InternalServerError:
                return new WebApiResult { Status = WebApiStatus.ServerDown, HttpStatus = httpStatus };

            default:
                return new WebApiResult { Status = WebApiStatus.Unexpected, HttpStatus = httpStatus };
        }
    }

    internal static TimeSpan? GetRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var retryAfter = response.Headers.RetryAfter;

        if (retryAfter?.Delta is { } delta)
            return delta;

        if (retryAfter?.Date is { } date)
            return date > now ? date - now : TimeSpan.Zero;

        return null;
    }

    /// <summary>The server's own validation messages are shown to the player: a few short lines, whatever it sent.</summary>
    private const int MaxProblemErrors = 8;
    private const int MaxProblemErrorLength = 200;

    /// <summary>
    /// Reads the field errors of an ASP.NET validation problem (<c>{"errors": {"Username": ["..."]}}</c>).
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadProblemErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);

            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Object)
                return [];

            return errors.EnumerateObject()
                .Where(x => x.Value.ValueKind == JsonValueKind.Array)
                .SelectMany(x => x.Value.EnumerateArray())
                .Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!)
                .Distinct()
                .Take(MaxProblemErrors)
                .Select(x => x.Length > MaxProblemErrorLength ? x[..MaxProblemErrorLength] : x)
                .ToList();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException)
        {
            return [];
        }
    }

    /// <summary>
    /// "45 seconds", "1 minute", "15 minutes". Rounds up, so the player never comes back too early.
    /// </summary>
    public static string FormatWait(TimeSpan? wait)
    {
        if (wait is not { } value || value <= TimeSpan.Zero)
            return "a few minutes";

        if (value < TimeSpan.FromMinutes(1))
        {
            var seconds = (int)Math.Ceiling(value.TotalSeconds);
            return seconds == 1 ? "1 second" : $"{seconds} seconds";
        }

        var minutes = (int)Math.Ceiling(value.TotalMinutes);
        return minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }
}
