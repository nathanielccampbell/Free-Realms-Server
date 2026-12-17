using System;
using System.Globalization;
using System.Net;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using NLog.Extensions.Logging;

using Sanctuary.Core.Configuration;
using Sanctuary.Core.Extensions;
using Sanctuary.Database;
using Sanctuary.WebAPI.Endpoints;
using Sanctuary.WebAPI.Options;
using Sanctuary.WebAPI.Security;
using Sanctuary.WebAPI.Status;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls();

// Local settings (git-ignored), then the environment and command line again so they still win.
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);
builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);

// Options
builder.Services.AddOptionsWithValidateOnStart<DatabaseOptions>()
    .BindConfiguration(DatabaseOptions.Section)
    .ValidateOnStart();

builder.Services.AddOptionsWithValidateOnStart<WebAPIOptions>()
    .BindConfiguration(WebAPIOptions.Section)
    .Validate(x => x.LaunchArguments?.Contains("Portrait:UploadUrl", StringComparison.OrdinalIgnoreCase) != true,
        "WebAPI:LaunchArguments must not contain Portrait:UploadUrl. Set WebAPI:PortraitUploadUrl instead; login adds a signed token to it.")
    .Validate(x => x.LaunchArguments?.Contains("GameCrashUrl", StringComparison.OrdinalIgnoreCase) != true,
        "WebAPI:LaunchArguments must not contain GameCrashUrl. Login empties it, as the last argument, so the game never opens a browser on a crash.")
    .Validate(x => string.IsNullOrEmpty(x.PortraitUploadUrl)
            || (Uri.TryCreate(x.PortraitUploadUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                && string.IsNullOrEmpty(uri.Query)
                && !x.PortraitUploadUrl.Contains(' ')),
        "WebAPI:PortraitUploadUrl must be an absolute http(s) URL with no query string, for example https://play.example.com/image.")
    .Validate(x => x.TrustedProxies.TrueForAll(p => IPAddress.TryParse(p, out _) || System.Net.IPNetwork.TryParse(p, out _)),
        "WebAPI:TrustedProxies must hold IP addresses or CIDR ranges.")
    .Validate(x => x.DeviceTokens is { MaxPerAccount: >= 1 } tokens
            && tokens.MemoryLifetime > TimeSpan.Zero
            && tokens.SavedIdleLifetime > TimeSpan.Zero
            && tokens.SavedAbsoluteLifetime > TimeSpan.Zero
            && tokens.RetryWindow >= TimeSpan.Zero
            && tokens.ReplacedRetention > TimeSpan.Zero
            && tokens.ReplacedRetention >= tokens.RetryWindow
            && tokens.ReplacedRetention <= TimeSpan.FromDays(365)
            && tokens.MaxFamilyTokens >= 2,
        "WebAPI:DeviceTokens needs lifetimes above zero, MaxPerAccount of at least 1, a RetryWindow of zero or more, a ReplacedRetention above zero, no shorter than RetryWindow and at most 365 days, and MaxFamilyTokens of at least 2. To turn device tokens off, set Enabled to false.")
    .ValidateOnStart();

var webAPIOptions = builder.Configuration.GetSection(WebAPIOptions.Section).Get<WebAPIOptions>() ?? new WebAPIOptions();

// Proxy Server / Load Balancer
// X-Forwarded-For and -Proto are honoured only from trusted proxies: loopback by default, so a TLS proxy on the
// same machine works with no setup, and a client talking to Kestrel directly can't pick its own address.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

    if (webAPIOptions.TrustedProxies.Count > 0)
    {
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (var proxy in webAPIOptions.TrustedProxies)
        {
            if (IPAddress.TryParse(proxy, out var address))
                options.KnownProxies.Add(address);
            else if (System.Net.IPNetwork.TryParse(proxy, out var network))
                options.KnownIPNetworks.Add(network);
        }
    }
});

builder.Services.Configure<ForwardedHeadersOptions>(builder.Configuration.GetSection("ForwardedHeadersOptions"));

// Abuse limits
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<PortraitUploadTokens>();
builder.Services.AddSingleton<DeviceTokenStore>();
builder.Services.AddHostedService<DeviceTokenPurgeService>();
builder.Services.AddSingleton<ServerStatusProbe>();
builder.Services.AddWebAPIRateLimiting(webAPIOptions.RateLimits);

// Database
builder.Services.AddDatabase(builder.Configuration);

// Logging
builder.Logging.ClearProviders();

#if DEBUG

builder.Logging.SetMinimumLevel(LogLevel.Debug);

builder.Services.AddHttpLogging(logging =>
{
    // Bodies carry passwords, session IDs and device tokens, so they are never logged.
    logging.LoggingFields = HttpLoggingFields.All & ~(HttpLoggingFields.RequestBody | HttpLoggingFields.ResponseBody);
});

#endif

var nlogConfigFile = builder.Environment.IsDevelopment()
    ? "NLog.Development.config"
    : "NLog.config";

builder.Logging.AddNLog(nlogConfigFile);

var app = builder.Build();

#if DEBUG
const bool isDebugBuild = true;
#else
const bool isDebugBuild = false;
#endif

if (!StartupChecks.Passes(app.Logger, isDebugBuild, StartupChecks.CheckBuild(isDebugBuild, app.Configuration)))
    return 1;

// Log files older than 30 days are deleted, at start and then daily (LogRetention).
using var logRetention = LogRetention.Start(app.Configuration, app.Logger);

#if DEBUG

app.UseHttpLogging();

#endif

// Configure the HTTP request pipeline.

app.UseForwardedHeaders();

app.UseRateLimiter();

app.MapAuthEndpoints();
app.MapDeviceTokenEndpoints();
app.MapPortraitEndpoints();
app.MapStatusEndpoints();

app.Run();

return 0;

// For the ASP.NET test host in Sanctuary.WebAPI.Tests.
public partial class Program;
