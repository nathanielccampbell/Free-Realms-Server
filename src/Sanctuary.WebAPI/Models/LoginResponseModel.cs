using System.Text.Json.Serialization;

namespace Sanctuary.WebAPI.Models;

public record class LoginResponseModel
{
    public required string SessionId { get; set; }
    public string? LaunchArguments { get; set; }

    // Left out of the answer entirely when the login didn't ask for a device token, so that answer is unchanged.

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceToken { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Username { get; set; }
}