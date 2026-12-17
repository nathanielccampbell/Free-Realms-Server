using System;
using System.Collections.Generic;

namespace Sanctuary.WebAPI.Options;

public class WebAPIOptions
{
    public const string Section = "WebAPI";

    /// <summary>
    /// Arguments handed to the client on login. Must not contain <c>Portrait:UploadUrl</c>;
    /// that argument is built per login from <see cref="PortraitUploadUrl"/>.
    /// </summary>
    public string? LaunchArguments { get; set; }

    /// <summary>
    /// Public base URL of the portrait endpoint, for example <c>https://play.example.com/image</c>.
    /// Each login appends a signed token to it. Leave it empty to turn portrait uploads off.
    /// </summary>
    public string? PortraitUploadUrl { get; set; }

    /// <summary>How long a portrait upload token from one login stays valid.</summary>
    public TimeSpan PortraitUploadTokenLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Largest portrait upload request accepted, in bytes.</summary>
    public long PortraitMaxRequestBytes { get; set; } = 1024 * 1024;

    /// <summary>Where portraits are stored, one folder per character guid.</summary>
    public string ImagesDirectory { get; set; } = "Images";

    /// <summary>
    /// Proxies (addresses or CIDR ranges) whose <c>X-Forwarded-For</c> is trusted. Empty means loopback only,
    /// which fits a reverse proxy on the same machine.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = [];

    /// <summary>The Login server that <c>/status</c> asks, host and UDP port. In Docker Compose, <c>sanctuary.login:20042</c>.</summary>
    public string StatusLoginServer { get; set; } = "127.0.0.1:20042";

    /// <summary>How long <c>/status</c> waits for the Login server before reporting it offline.</summary>
    public TimeSpan StatusTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long one answer from the Login server is reused, so the status page can't flood it.</summary>
    public TimeSpan StatusCacheDuration { get; set; } = TimeSpan.FromSeconds(10);

    public RateLimitOptions RateLimits { get; set; } = new();

    public LoginLockoutOptions LoginLockout { get; set; } = new();

    public DeviceTokenOptions DeviceTokens { get; set; } = new();
}

/// <summary>Per-client-address request limits. Behind a proxy the address comes from <c>X-Forwarded-For</c>.</summary>
public class RateLimitOptions
{
    public int LoginPerMinute { get; set; } = 10;

    public int RegisterPerHour { get; set; } = 5;

    public int ImagePerMinute { get; set; } = 6;

    public int StatusPerMinute { get; set; } = 30;

    /// <summary><c>POST /session</c>: one per Play for a signed-in launcher.</summary>
    public int SessionPerMinute { get; set; } = 10;

    public int LogoutPerMinute { get; set; } = 10;

    /// <summary><c>POST /password</c>. Wrong old passwords are also counted by the login lockout, shared with <c>/login</c>.</summary>
    public int PasswordPerMinute { get; set; } = 10;
}

/// <summary>
/// Device tokens: the per-PC sign-in key a launcher gets from <c>/login</c> and trades at <c>/session</c>
/// (<c>docs/webapi.md</c>, "Device tokens").
/// </summary>
public class DeviceTokenOptions
{
    /// <summary>
    /// The switch, off until it is set: nothing hands out tokens before a launcher that uses them is released. When
    /// false, <c>/login</c> issues no token (and ignores <c>device</c>), and <c>/session</c> answers 404, so launchers
    /// fall back to asking for the password. <c>/logout</c> keeps working.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>How long a <c>"memory"</c> token's family lasts after the password was typed, however often it's used.</summary>
    public TimeSpan MemoryLifetime { get; set; } = TimeSpan.FromHours(12);

    /// <summary>A <c>"saved"</c> token is refused once it has gone unused for this long.</summary>
    public TimeSpan SavedIdleLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>A <c>"saved"</c> token's family ends this long after the password was typed, however often it's used.</summary>
    public TimeSpan SavedAbsoluteLifetime { get; set; } = TimeSpan.FromDays(90);

    /// <summary>Signed-in PCs per account. One more signs out the PC that has gone unused longest.</summary>
    public int MaxPerAccount { get; set; } = 10;

    /// <summary>
    /// How long after an exchange the replaced token may be sent once more, for a launcher whose answer got lost.
    /// Only while the token that replaced it is still unused. Zero turns the retry off.
    /// </summary>
    public TimeSpan RetryWindow { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a replaced token is remembered after it was replaced. Until then, sending it again revokes its whole
    /// sign-in (two parties hold the chain); afterwards it is an unknown token, refused and nothing more. The default
    /// is <see cref="SavedIdleLifetime"/>'s: a player's own token is good for that long unused, so a copy that was
    /// traded first is caught whenever the player comes back while theirs would still have worked. Shorter keeps
    /// fewer rows and misses a player who was away longer than this; at most a year.
    /// </summary>
    public TimeSpan ReplacedRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// The most tokens one sign-in holds: its current one and the replaced ones still remembered. A PC that has
    /// traded its token this often within <see cref="ReplacedRetention"/> is answered 429 at <c>/session</c> until
    /// the oldest are forgotten; a password sign-in starts a new one at once. The default is 30 Plays a day for
    /// the default <see cref="ReplacedRetention"/>.
    /// </summary>
    public int MaxFamilyTokens { get; set; } = 900;
}

/// <summary>
/// Temporary lockouts after failed logins. Every lockout expires on its own.
/// </summary>
public class LoginLockoutOptions
{
    /// <summary>Failures from one address on one account before that address is locked out of it.</summary>
    public int FailuresPerAddress { get; set; } = 5;

    /// <summary>First lockout for an address. Each further failure doubles it, up to <see cref="MaxLockout"/>.</summary>
    public TimeSpan BaseLockout { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan MaxLockout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>An address's failure count starts again from zero after this long without a failure.</summary>
    public TimeSpan ForgetFailuresAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Failures from all addresses together, within <see cref="AccountWindow"/>, before the account is locked for
    /// <see cref="AccountWindow"/>. Addresses that have logged into the account before are not affected.
    /// </summary>
    public int FailuresPerAccount { get; set; } = 20;

    public TimeSpan AccountWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How long an address that logged in successfully stays exempt from the account-wide lockout.</summary>
    public TimeSpan TrustedAddressLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Most accounts and account/address pairs tracked at once, to bound memory.</summary>
    public int MaxTrackedEntries { get; set; } = 100_000;
}
