namespace Launcher.Models;

/// <summary>Body of <c>POST /password</c>. Held only for the one request.</summary>
public sealed class ChangePasswordRequest
{
    public required string Username { get; set; }
    public required string OldPassword { get; set; }
    public required string NewPassword { get; set; }
}