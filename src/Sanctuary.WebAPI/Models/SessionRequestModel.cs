namespace Sanctuary.WebAPI.Models;

/// <summary>Body of <c>POST /session</c>. The token is a credential: it's only ever read from here.</summary>
public class SessionRequestModel
{
    public string? DeviceToken { get; set; }
}
