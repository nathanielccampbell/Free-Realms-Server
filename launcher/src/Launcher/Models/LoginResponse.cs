namespace Launcher.Models;

/// <summary>
/// The answer to <c>/login</c> and to <c>/session</c>. <see cref="DeviceToken"/> is a credential: nothing here may print
/// it, so it never goes into a log line, a toast or a string that is built from this object.
/// </summary>
public sealed class LoginResponse
{
    public required string SessionId { get; set; }

    public string? LaunchArguments { get; set; }

    /// <summary>Only when the login asked for a device token and the server supports them. Already checked by <see cref="Helpers.WebApiClient"/>.</summary>
    public string? DeviceToken { get; set; }

    /// <summary>The account name as the server stores it. Already checked by <see cref="Helpers.WebApiClient"/>.</summary>
    public string? Username { get; set; }

    public override string ToString() => nameof(LoginResponse);
}