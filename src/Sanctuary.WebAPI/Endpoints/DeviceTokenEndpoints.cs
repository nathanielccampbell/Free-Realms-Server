using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

using Sanctuary.WebAPI.Models;
using Sanctuary.WebAPI.Options;
using Sanctuary.WebAPI.Security;

namespace Sanctuary.WebAPI.Endpoints;

/// <summary>
/// <c>/session</c> and <c>/logout</c>: what a launcher does with the device token <c>/login</c> gave it
/// (<see cref="DeviceTokenStore"/>). The token is read from the JSON body only. It must never be accepted from, or
/// written to, a URL, a header, a log line or an error message: WebAPI and the proxy in front of it log paths.
/// </summary>
public static class DeviceTokenEndpoints
{
    /// <summary>The bodies are one short string and a flag.</summary>
    private const long MaxRequestBytes = 4 * 1024;

    public static void MapDeviceTokenEndpoints(this WebApplication app)
    {
        app.MapPost("/session", SessionHandlerAsync)
            .RequireRateLimiting(RateLimiting.SessionPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));

        app.MapPost("/logout", LogoutHandlerAsync)
            .RequireRateLimiting(RateLimiting.LogoutPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));
    }

    private static async Task<IResult> SessionHandlerAsync(
        HttpContext context,
        SessionRequestModel request,
        CancellationToken cancellationToken,
        IOptionsSnapshot<WebAPIOptions> webAPIOptions,
        DeviceTokenStore deviceTokens,
        PortraitUploadTokens portraitUploadTokens)
    {
        var options = webAPIOptions.Value;

        if (!options.DeviceTokens.Enabled)
            return Results.NotFound();

        // Nothing here touches LoginThrottle: a refused token must not count towards the password lockout, or a
        // stale launcher could lock its own player out.
        var exchange = await deviceTokens.ExchangeAsync(request.DeviceToken, options.DeviceTokens, ClientAddress.GetKey(context), cancellationToken);

        // The answer may carry a credential: nothing between here and the launcher should keep a copy.
        context.Response.Headers.CacheControl = "no-store";

        // A good token whose sign-in has traded tokens as often as it may for now: nothing was replaced. Retry-After
        // says when the oldest of them is forgotten, which can be days: a launcher offers the password meanwhile.
        if (exchange.Status == DeviceTokenExchangeStatus.TooMany)
        {
            context.Response.Headers.RetryAfter = RateLimiting.RetryAfterSeconds(exchange.RetryAfter);

            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        // 401 or 403 and nothing else: the answer never says why a token was refused.
        return exchange.Status switch
        {
            DeviceTokenExchangeStatus.Exchanged => Results.Ok(new SessionResponseModel
            {
                SessionId = exchange.SessionId,
                LaunchArguments = AuthEndpoints.BuildLaunchArguments(options, portraitUploadTokens.Create(exchange.UserId, options.PortraitUploadTokenLifetime)),
                DeviceToken = exchange.DeviceToken,
                Username = exchange.Username
            }),
            DeviceTokenExchangeStatus.Banned => Results.StatusCode(StatusCodes.Status403Forbidden),
            _ => Results.Unauthorized()
        };
    }

    /// <summary>
    /// Always 200, whatever was sent, so it can't be used to test tokens. It works with device tokens turned off
    /// too: a PC that signed out then must stay signed out if they are turned on again.
    /// </summary>
    private static async Task<IResult> LogoutHandlerAsync(
        HttpContext context,
        LogoutRequestModel request,
        CancellationToken cancellationToken,
        DeviceTokenStore deviceTokens)
    {
        await deviceTokens.RevokeAsync(request.DeviceToken, request.Everywhere, ClientAddress.GetKey(context), cancellationToken);

        return Results.Ok();
    }
}
