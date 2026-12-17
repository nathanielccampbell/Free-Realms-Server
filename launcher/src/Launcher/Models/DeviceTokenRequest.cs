namespace Launcher.Models;

/// <summary>Body of <c>/session</c> and <c>/logout</c>. The token is a credential: it only ever travels in this JSON body.</summary>
public sealed class DeviceTokenRequest
{
    public required string DeviceToken { get; set; }

    /// <summary>Only <c>/logout</c> reads it. Left out of <c>/session</c> bodies.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Everywhere { get; set; }

    public override string ToString() => nameof(DeviceTokenRequest);
}