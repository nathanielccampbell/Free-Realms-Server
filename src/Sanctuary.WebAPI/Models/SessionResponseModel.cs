namespace Sanctuary.WebAPI.Models;

public record class SessionResponseModel
{
    public required string SessionId { get; set; }
    public string? LaunchArguments { get; set; }

    /// <summary>Replaces the token that was sent, which no longer works.</summary>
    public required string DeviceToken { get; set; }

    public required string Username { get; set; }
}
