namespace Sanctuary.WebAPI.Models;

/// <summary>Body of <c>POST /logout</c>.</summary>
public class LogoutRequestModel
{
    public string? DeviceToken { get; set; }

    /// <summary>Sign out every PC of the account, not only the one that holds the token.</summary>
    public bool Everywhere { get; set; }
}
