using System.Text.Json.Serialization;

namespace Launcher.Models;

public sealed class LoginRequest
{
    public required string Username { get; set; }
    public required string Password { get; set; }

    // The three below are left out of the request when unset, so a login that asks for nothing extra is the same
    // bytes older launchers sent (older servers would ignore them, but a stricter one might not).

    /// <summary>"memory" asks the server for a device token as well (docs/webapi.md, "Contract for the launcher").</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Device { get; set; }

    /// <summary>Signs the account out of every other PC first. Only sent when the player asked for it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SignOutOthers { get; set; }
}