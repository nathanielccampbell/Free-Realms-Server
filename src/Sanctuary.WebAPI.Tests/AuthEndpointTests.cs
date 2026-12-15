using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Database;
using Sanctuary.WebAPI.Endpoints;
using Sanctuary.WebAPI.Options;

namespace Sanctuary.WebAPI.Tests;

[TestClass]
public class AuthEndpointTests
{
    private static Dictionary<string, string?> Lockout(int perAddress = 3, int perAccount = 1000) => new()
    {
        ["WebAPI:LoginLockout:FailuresPerAddress"] = perAddress.ToString(),
        ["WebAPI:LoginLockout:FailuresPerAccount"] = perAccount.ToString(),
        ["WebAPI:LoginLockout:BaseLockout"] = "00:01:00",
        ["WebAPI:LoginLockout:MaxLockout"] = "00:04:00",
        ["WebAPI:LoginLockout:AccountWindow"] = "00:15:00",
    };

    [TestMethod]
    public async Task LoginReturnsSessionAndASignedPortraitUploadUrl()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var response = await host.LoginAsync("alice");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<LoginBody>();

        Assert.IsNotNull(body);
        Assert.IsFalse(string.IsNullOrEmpty(body.SessionId));
        Assert.MatchesRegex(
            new Regex("^AssetDelivery:IndirectServerAddress=http://assets.example Portrait:UploadUrl=https://play.example/image/[0-9a-f]{64} WebResources:GameCrashUrl=$"),
            body.LaunchArguments);
    }

    [TestMethod]
    public async Task EachLoginGetsItsOwnUploadToken()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var alice = await host.GetPortraitUploadPathAsync("alice");
        var bob = await host.GetPortraitUploadPathAsync("bob");

        Assert.AreNotEqual(alice, bob);
    }

    [TestMethod]
    public async Task WrongPasswordAndUnknownUserAreBothUnauthorized()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var wrongPassword = await host.LoginAsync("alice", "wrong-password");
        using var unknownUser = await host.LoginAsync("nobody", "wrong-password");

        Assert.AreEqual(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, unknownUser.StatusCode);
    }

    [TestMethod]
    public async Task BannedAccountIsForbidden()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var response = await host.LoginAsync("banned");

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task OverlongCredentialsAreRejectedBeforeLookup()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var longUsername = await host.LoginAsync(new string('a', 51));
        using var longPassword = await host.LoginAsync("alice", new string('a', 101));

        Assert.AreEqual(HttpStatusCode.BadRequest, longUsername.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, longPassword.StatusCode);
    }

    [TestMethod]
    public async Task RepeatedFailuresLockTheAddressOutEvenWithTheRightPassword()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        for (var i = 0; i < 3; i++)
        {
            using var failure = await host.LoginAsync("alice", "wrong-password");
            Assert.AreEqual(HttpStatusCode.Unauthorized, failure.StatusCode);
        }

        using var locked = await host.LoginAsync("alice");

        Assert.AreEqual((HttpStatusCode)429, locked.StatusCode);
        Assert.AreEqual(TimeSpan.FromMinutes(1), locked.Headers.RetryAfter?.Delta);
    }

    [TestMethod]
    public async Task LockoutExpires()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        for (var i = 0; i < 3; i++)
            (await host.LoginAsync("alice", "wrong-password")).Dispose();

        host.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));

        using var response = await host.LoginAsync("alice");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task LockoutGrowsButNeverPastTheCap()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        var retryAfters = new List<TimeSpan>();

        for (var i = 0; i < 8; i++)
        {
            (await host.LoginAsync("alice", "wrong-password")).Dispose();

            using var probe = await host.LoginAsync("alice", "wrong-password");

            if (probe.Headers.RetryAfter?.Delta is { } retryAfter)
            {
                retryAfters.Add(retryAfter);
                host.Time.Advance(retryAfter + TimeSpan.FromSeconds(1));
            }
        }

        // 1, 2, 4 minutes, then held at the 4 minute cap.
        Assert.AreEqual(TimeSpan.FromMinutes(1), retryAfters[0]);
        Assert.AreEqual(TimeSpan.FromMinutes(2), retryAfters[1]);
        Assert.IsTrue(retryAfters.All(x => x <= TimeSpan.FromMinutes(4)));
        Assert.AreEqual(TimeSpan.FromMinutes(4), retryAfters[^1]);

        host.Time.Advance(TimeSpan.FromMinutes(5));

        using var response = await host.LoginAsync("alice");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task AnAttackersLockoutDoesNotLockOutTheOwnerElsewhere()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        for (var i = 0; i < 5; i++)
            (await host.LoginAsync("alice", "wrong-password", address: "203.0.113.66")).Dispose();

        using var attacker = await host.LoginAsync("alice", address: "203.0.113.66");
        using var owner = await host.LoginAsync("alice", address: "198.51.100.20");

        Assert.AreEqual((HttpStatusCode)429, attacker.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, owner.StatusCode);
    }

    [TestMethod]
    public async Task UnknownUsernamesLockOutTheSameWay()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        for (var i = 0; i < 3; i++)
            (await host.LoginAsync("nobody", "wrong-password")).Dispose();

        using var response = await host.LoginAsync("nobody", "wrong-password");

        Assert.AreEqual((HttpStatusCode)429, response.StatusCode);
    }

    [TestMethod]
    public async Task UsernameCaseDoesNotDodgeTheLockout()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        (await host.LoginAsync("alice", "wrong-password")).Dispose();
        (await host.LoginAsync("ALICE", "wrong-password")).Dispose();
        (await host.LoginAsync("Alice", "wrong-password")).Dispose();

        using var response = await host.LoginAsync("alice");

        Assert.AreEqual((HttpStatusCode)429, response.StatusCode);
    }

    [TestMethod]
    [DataRow(" alice")]
    [DataRow("alice\t")]
    [DataRow("alic\u00e9")]
    [DataRow("al\u0131ce")]
    [DataRow("alice\n")]
    [DataRow("ali ce")]
    [DataRow("\uff41lice")]
    public async Task ANameRegistrationWouldRefuseIsUnknownEvenWithTheRightPassword(string username)
    {
        // The test database compares names exactly, so this shows only that such names are refused before the
        // lookup, as an unknown name is.
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var response = await host.LoginAsync(username);
        using var unknown = await host.LoginAsync("nobody");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(await unknown.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task TrailingSpacesStillSignInAndShareTheLockout()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        using (var spaced = await host.LoginAsync("alice  "))
            Assert.AreEqual(HttpStatusCode.OK, spaced.StatusCode, "launchers send what was typed, trailing spaces included");

        for (var i = 0; i < 3; i++)
            (await host.LoginAsync("alice" + new string(' ', i + 1), "wrong-password")).Dispose();

        using var plain = await host.LoginAsync("alice");

        Assert.AreEqual((HttpStatusCode)429, plain.StatusCode, "failures with trailing spaces count against the same name");
    }

    [TestMethod]
    public void AccountNamesAreWhatRegistrationAccepts()
    {
        foreach (var name in new[] { "abc", "alice", "Alice_2.0", new string('a', 50), "___", "..." })
            Assert.IsTrue(Sanctuary.WebAPI.Security.AccountNames.IsValid(name), name);

        foreach (var name in new[] { null, "", "ab", new string('a', 51), "alice ", "alic\u00e9", "al\u0131ce", "\u212Aelvin", "alice\n", "a-b-c", "a\u200Bbc" })
            Assert.IsFalse(Sanctuary.WebAPI.Security.AccountNames.IsValid(name), name);

        // The register attribute uses the same pattern and lengths.
        var property = typeof(Sanctuary.WebAPI.Models.RegisterRequestModel).GetProperty("Username")!;
        var pattern = (System.ComponentModel.DataAnnotations.RegularExpressionAttribute)property
            .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RegularExpressionAttribute), false).Single();
        var length = (System.ComponentModel.DataAnnotations.StringLengthAttribute)property
            .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.StringLengthAttribute), false).Single();

        Assert.AreEqual(Sanctuary.WebAPI.Security.AccountNames.Pattern, pattern.Pattern);
        Assert.AreEqual(Sanctuary.WebAPI.Security.AccountNames.MinLength, length.MinimumLength);
        Assert.AreEqual(Sanctuary.WebAPI.Security.AccountNames.MaxLength, length.MaximumLength);
    }

    [TestMethod]
    public async Task SpreadOutGuessingLocksTheAccountExceptForAddressesThatLoggedInBefore()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 100, perAccount: 4));
        await host.StartAsync();

        const string home = "198.51.100.20";

        using (var earlier = await host.LoginAsync("alice", address: home))
            Assert.AreEqual(HttpStatusCode.OK, earlier.StatusCode);

        for (var i = 0; i < 4; i++)
            (await host.LoginAsync("alice", "wrong-password", address: $"203.0.113.{i + 1}")).Dispose();

        using var newAddress = await host.LoginAsync("alice", address: "192.0.2.50");
        using var homeAddress = await host.LoginAsync("alice", address: home);

        Assert.AreEqual((HttpStatusCode)429, newAddress.StatusCode);
        Assert.AreEqual(TimeSpan.FromMinutes(15), newAddress.Headers.RetryAfter?.Delta);
        Assert.AreEqual(HttpStatusCode.OK, homeAddress.StatusCode);

        host.Time.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));

        using var afterWindow = await host.LoginAsync("alice", address: "192.0.2.50");

        Assert.AreEqual(HttpStatusCode.OK, afterWindow.StatusCode);
    }

    [TestMethod]
    public async Task LoginIsRateLimitedPerAddress()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:RateLimits:LoginPerMinute"] = "3" });
        await host.StartAsync();

        for (var i = 0; i < 3; i++)
        {
            using var allowed = await host.LoginAsync("alice");
            Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        }

        using var limited = await host.LoginAsync("alice");
        using var otherAddress = await host.LoginAsync("alice", address: "198.51.100.99");

        Assert.AreEqual((HttpStatusCode)429, limited.StatusCode);
        Assert.IsNotNull(limited.Headers.RetryAfter?.Delta);
        Assert.AreEqual(HttpStatusCode.OK, otherAddress.StatusCode);
    }

    [TestMethod]
    public async Task IPv6AddressesInOneSlash64ShareALimit()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:RateLimits:LoginPerMinute"] = "2" });
        await host.StartAsync();

        (await host.LoginAsync("alice", address: "2001:db8:1:2::1")).Dispose();
        (await host.LoginAsync("alice", address: "2001:db8:1:2::2")).Dispose();

        using var sameSlash64 = await host.LoginAsync("alice", address: "2001:db8:1:2:ffff::3");
        using var otherSlash64 = await host.LoginAsync("alice", address: "2001:db8:1:3::1");

        Assert.AreEqual((HttpStatusCode)429, sameSlash64.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, otherSlash64.StatusCode);
    }

    [TestMethod]
    public async Task RegisterIsRateLimitedPerAddress()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:RateLimits:RegisterPerHour"] = "2" });
        await host.StartAsync();

        var client = host.CreateClient(WebAPIHost.DefaultAddress);

        for (var i = 0; i < 2; i++)
        {
            using var allowed = await client.PostAsJsonAsync("/register", new { username = $"newuser{i}", password = "password123" });
            Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        }

        using var limited = await client.PostAsJsonAsync("/register", new { username = "newuser9", password = "password123" });

        Assert.AreEqual((HttpStatusCode)429, limited.StatusCode);
        Assert.IsNotNull(limited.Headers.RetryAfter?.Delta);

        using var login = await host.LoginAsync("newuser9", "password123", address: "198.51.100.99");

        Assert.AreEqual(HttpStatusCode.Unauthorized, login.StatusCode, "a rate-limited registration must not create the account");
    }

    /// <summary>
    /// The ranked-plot competition lets an account vote once it's a few days old, so registration records the exact
    /// time, in UTC, rather than leaving it to the database default (a date only, on SQLite).
    /// </summary>
    [TestMethod]
    public async Task RegisterRecordsWhenTheAccountWasCreated()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();
        host.Time.Advance(TimeSpan.FromHours(7.5));

        var client = host.CreateClient(WebAPIHost.DefaultAddress);
        using var response = await client.PostAsJsonAsync("/register", new { username = "newuser", password = "password123" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var dbContextFactory = host.Services.GetRequiredService<IDbContextFactory<DatabaseContext>>();
        await using var dbContext = await dbContextFactory.CreateDbContextAsync();
        var created = await dbContext.Users
            .Where(user => user.Username == "newuser")
            .Select(user => user.Created)
            .SingleAsync();

        Assert.AreEqual(host.Time.GetUtcNow(), created);
    }

    [TestMethod]
    public async Task ForwardedForIsTrustedFromALocalProxy()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:RateLimits:LoginPerMinute"] = "1" });
        await host.StartAsync();

        // Two players behind the same local TLS proxy are counted separately.
        using var first = await host.CreateClient("127.0.0.1", forwardedFor: "203.0.113.1").PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password });
        using var second = await host.CreateClient("127.0.0.1", forwardedFor: "203.0.113.2").PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password });

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
    }

    [TestMethod]
    public async Task ForwardedForIsIgnoredFromAnyoneElse()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:RateLimits:LoginPerMinute"] = "1" });
        await host.StartAsync();

        // A client talking to WebAPI directly can't pick a fresh address per request.
        using var first = await host.CreateClient("198.51.100.7", forwardedFor: "203.0.113.1").PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password });
        using var second = await host.CreateClient("198.51.100.7", forwardedFor: "203.0.113.2").PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password });

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual((HttpStatusCode)429, second.StatusCode);
    }

    [TestMethod]
    public async Task ConfiguredProxyNetworkIsTrusted()
    {
        using var host = new WebAPIHost(new()
        {
            ["WebAPI:RateLimits:LoginPerMinute"] = "1",
            ["WebAPI:TrustedProxies:0"] = "172.16.0.0/12",
        });
        await host.StartAsync();

        using var first = await host.CreateClient("172.18.0.1", forwardedFor: "203.0.113.1").PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password });
        using var second = await host.CreateClient("172.18.0.1", forwardedFor: "203.0.113.2").PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password });

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
    }

    [TestMethod]
    public void TheCrashPageIsEmptiedByTheLastArgument()
    {
        // An empty value anywhere but last would take the next argument as the crash page (the client's parser).
        Assert.AreEqual("WebResources:GameCrashUrl=",
            AuthEndpoints.BuildLaunchArguments(new WebAPIOptions(), "token"));
        Assert.AreEqual("A:B=c Portrait:UploadUrl=https://play.example/image/token WebResources:GameCrashUrl=",
            AuthEndpoints.BuildLaunchArguments(new WebAPIOptions { LaunchArguments = " A:B=c ", PortraitUploadUrl = "https://play.example/image/" }, "token"));
    }

    [TestMethod]
    public void GameCrashUrlInLaunchArgumentsRefusesToStart()
    {
        using var host = new WebAPIHost(new()
        {
            ["WebAPI:LaunchArguments"] = "WebResources:GameCrashUrl=https://example.com/",
        });

        var exception = Assert.Throws<Exception>(() => host.CreateClient());

        Assert.Contains("must not contain GameCrashUrl", exception.ToString());
    }

    [TestMethod]
    public void PortraitUploadUrlInLaunchArgumentsRefusesToStart()
    {
        using var host = new WebAPIHost(new()
        {
            ["WebAPI:LaunchArguments"] = "Portrait:UploadUrl=http://127.0.0.1:20040/image",
        });

        var exception = Assert.Throws<Exception>(() => host.CreateClient());

        Assert.Contains("must not contain Portrait:UploadUrl", exception.ToString());
    }
}
