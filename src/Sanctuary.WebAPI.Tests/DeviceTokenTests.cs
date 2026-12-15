using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Database.Entities;
using Sanctuary.WebAPI.Security;

namespace Sanctuary.WebAPI.Tests;

/// <summary>
/// Device tokens (<c>docs/webapi.md</c>, "Device tokens"): <c>/login</c> with <c>device</c>, <c>/session</c> and
/// <c>/logout</c>. Token lifetimes run on the host's test clock.
/// </summary>
[TestClass]
public class DeviceTokenTests
{
    private const HttpStatusCode TooManyRequests = (HttpStatusCode)429;

    private static readonly Regex TokenShape = new("^[A-Za-z0-9_-]{43}$");

    private static readonly TimeSpan JustOver = TimeSpan.FromSeconds(1);

    /// <summary>A string shaped like a token that the server never issued.</summary>
    private static string UnknownToken() => new('A', DeviceTokenStore.TokenLength);

    private static async Task AssertRefusedAsync(WebAPIHost host, string? deviceToken, string? because = null)
    {
        using var response = await host.SessionAsync(deviceToken);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, because);
        Assert.AreEqual(string.Empty, await response.Content.ReadAsStringAsync(), "a refusal must not say why");
    }

    // ---- /login ----

    [TestMethod]
    public async Task ALoginWithNoDeviceAnswersExactlyAsBefore()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        // Today's answer, byte for byte: two properties and nothing else.
        var oldAnswer = new Regex("^\\{\"sessionId\":\"[0-9a-f]{32}\",\"launchArguments\":\"AssetDelivery:IndirectServerAddress=http://assets\\.example Portrait:UploadUrl=https://play\\.example/image/[0-9a-f]{64} WebResources:GameCrashUrl=\"\\}$");

        using var plain = await host.LoginAsync("alice");
        using var explicitNull = await host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password, device = (string?)null, label = "ignored" });

        Assert.AreEqual(HttpStatusCode.OK, plain.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, explicitNull.StatusCode);
        Assert.MatchesRegex(oldAnswer, await plain.Content.ReadAsStringAsync());
        Assert.MatchesRegex(oldAnswer, await explicitNull.Content.ReadAsStringAsync());
        Assert.AreEqual("application/json; charset=utf-8", plain.Content.Headers.ContentType?.ToString());
        Assert.IsNull(plain.Headers.CacheControl, "no new header either");

        await using var dbContext = await host.CreateDbContextAsync();

        Assert.AreEqual(0, await dbContext.DeviceTokens.CountAsync(), "a login with no device must not issue a token");
    }

    [TestMethod]
    public async Task ALoginWithDeviceAlsoReturnsATokenAndTheStoredUsername()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice", "saved", label: "  Nate's\tPC\u0007  ");

        Assert.MatchesRegex(TokenShape, login.DeviceToken);
        Assert.AreEqual("alice", login.Username);
        Assert.MatchesRegex(new Regex("^[0-9a-f]{32}$"), login.SessionId);
        Assert.IsNotNull(login.LaunchArguments);

        await using var dbContext = await host.CreateDbContextAsync();

        var stored = await dbContext.DeviceTokens.Include(x => x.User).SingleAsync();

        // Only the hash is stored.
        CollectionAssert.AreEqual(SHA256.HashData(Encoding.ASCII.GetBytes(login.DeviceToken!)), stored.TokenHash);
        Assert.AreEqual("alice", stored.User.Username);
        Assert.AreEqual(DeviceTokenKind.Saved, stored.Kind);
        Assert.AreEqual("Nate'sPC", stored.Label, "control characters are dropped from the label");

        // To the millisecond: MariaDB keeps microseconds, the clock has more.
        var now = host.Time.GetUtcNow().UtcDateTime;

        Assert.IsLessThan(TimeSpan.FromMilliseconds(1), (stored.Created - now).Duration());
        Assert.IsLessThan(TimeSpan.FromMilliseconds(1), (stored.IdleExpires - now - TimeSpan.FromDays(30)).Duration());
        Assert.IsLessThan(TimeSpan.FromMilliseconds(1), (stored.AbsoluteExpires - now - TimeSpan.FromDays(90)).Duration());
        Assert.IsNull(stored.LastUsed);
        Assert.IsNull(stored.RevokedAt);
        Assert.IsNull(stored.ReplacedById);
    }

    [TestMethod]
    public async Task AnswersThatCarryATokenAreMarkedNotToBeStored()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var login = await host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password, device = "saved" });

        Assert.AreEqual(HttpStatusCode.OK, login.StatusCode);
        Assert.IsTrue(login.Headers.CacheControl?.NoStore);

        var token = (await login.Content.ReadFromJsonAsync<DeviceLoginBody>())!.DeviceToken;

        using var session = await host.SessionAsync(token);

        Assert.AreEqual(HttpStatusCode.OK, session.StatusCode);
        Assert.IsTrue(session.Headers.CacheControl?.NoStore);
    }

    [TestMethod]
    public async Task AnUnknownDeviceKindOrAnOverlongLabelIsABadRequest()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var client = host.CreateClient(WebAPIHost.DefaultAddress);

        using var badKind = await client.PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password, device = "forever" });
        using var longLabel = await client.PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password, device = "memory", label = new string('x', 41) });

        Assert.AreEqual(HttpStatusCode.BadRequest, badKind.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, longLabel.StatusCode);

        await using var dbContext = await host.CreateDbContextAsync();

        Assert.AreEqual(0, await dbContext.DeviceTokens.CountAsync());
    }

    [TestMethod]
    public async Task AWrongPasswordGetsNoTokenEvenWithDevice()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var client = host.CreateClient(WebAPIHost.DefaultAddress);

        using var wrongPassword = await client.PostAsJsonAsync("/login", new { username = "alice", password = "wrong-password", device = "saved" });
        using var banned = await client.PostAsJsonAsync("/login", new { username = "banned", password = WebAPIHost.Password, device = "saved" });

        Assert.AreEqual(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, banned.StatusCode);

        await using var dbContext = await host.CreateDbContextAsync();

        Assert.AreEqual(0, await dbContext.DeviceTokens.CountAsync());
    }

    // ---- /session: rotation ----

    [TestMethod]
    public async Task AnExchangeStartsASessionJustAsALoginDoes()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var exchange = await host.ExchangeAsync(login.DeviceToken!);

        Assert.MatchesRegex(new Regex("^[0-9a-f]{32}$"), exchange.SessionId);
        Assert.AreNotEqual(login.SessionId, exchange.SessionId);
        Assert.AreEqual("alice", exchange.Username);
        Assert.MatchesRegex(TokenShape, exchange.DeviceToken);
        Assert.AreNotEqual(login.DeviceToken, exchange.DeviceToken);
        Assert.MatchesRegex(
            new Regex("^AssetDelivery:IndirectServerAddress=http://assets.example Portrait:UploadUrl=https://play.example/image/[0-9a-f]{64} WebResources:GameCrashUrl=$"),
            exchange.LaunchArguments);

        await using var dbContext = await host.CreateDbContextAsync();

        // What the Login server reads: the session, and when it was made.
        var alice = await dbContext.Users.SingleAsync(x => x.Username == "alice");

        Assert.AreEqual(exchange.SessionId, alice.Session);
        Assert.IsNotNull(alice.SessionCreated);
        Assert.IsLessThan(TimeSpan.FromMinutes(1), (DateTimeOffset.UtcNow - alice.SessionCreated.Value).Duration());
    }

    [TestMethod]
    public async Task AfterAnExchangeTheNewTokenWorksAndTheOldOneDoesNot()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var first = await host.ExchangeAsync(login.DeviceToken!);
        var second = await host.ExchangeAsync(first.DeviceToken!);

        Assert.AreNotEqual(first.DeviceToken, second.DeviceToken);

        await AssertRefusedAsync(host, login.DeviceToken, "a replaced token must not work");
    }

    [TestMethod]
    public async Task ReusingAnOldTokenRevokesTheFamilyAndTheNewestTokenFailsToo()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var otherPc = await host.LoginWithDeviceAsync("alice");

        var first = await host.ExchangeAsync(login.DeviceToken!);
        var newest = await host.ExchangeAsync(first.DeviceToken!);

        // A copy of the first token turns up after the chain has moved on.
        await AssertRefusedAsync(host, login.DeviceToken);
        await AssertRefusedAsync(host, newest.DeviceToken, "the whole family is revoked once an old token is reused");
        await AssertRefusedAsync(host, first.DeviceToken);

        // Another PC of the same account is another family, and is left alone.
        await host.ExchangeAsync(otherPc.DeviceToken!);
    }

    [TestMethod]
    public async Task ReuseAfterTheRetryWindowRevokesTheFamilyEvenIfTheReplacementWasNeverUsed()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var replacement = await host.ExchangeAsync(login.DeviceToken!);

        host.Time.Advance(TimeSpan.FromSeconds(60) + JustOver);

        await AssertRefusedAsync(host, login.DeviceToken);
        await AssertRefusedAsync(host, replacement.DeviceToken);
    }

    // ---- /session: the one retry (decision 4) ----

    [TestMethod]
    public async Task ALostAnswerMayBeRetriedOnceWithinTheWindow()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");

        // The answer to this exchange never reaches the launcher...
        var lost = await host.ExchangeAsync(login.DeviceToken!);

        host.Time.Advance(TimeSpan.FromSeconds(59));

        // ...so it sends the same token again, and gets a working one.
        var retried = await host.ExchangeAsync(login.DeviceToken!);

        Assert.AreNotEqual(lost.DeviceToken, retried.DeviceToken);

        var next = await host.ExchangeAsync(retried.DeviceToken!);

        await host.ExchangeAsync(next.DeviceToken!);
    }

    [TestMethod]
    public async Task TheRetryWorksOnlyOnce()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");

        await host.ExchangeAsync(login.DeviceToken!);

        var retried = await host.ExchangeAsync(login.DeviceToken!);

        await AssertRefusedAsync(host, login.DeviceToken, "a second retry is a reuse");
        await AssertRefusedAsync(host, retried.DeviceToken, "and a reuse revokes the family");
    }

    [TestMethod]
    public async Task TheRetryIsRefusedOnceTheReplacementWasUsed()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var replacement = await host.ExchangeAsync(login.DeviceToken!);
        var newest = await host.ExchangeAsync(replacement.DeviceToken!);

        // Still inside the window, but the answer clearly arrived: its token has been used.
        await AssertRefusedAsync(host, login.DeviceToken);
        await AssertRefusedAsync(host, newest.DeviceToken);
    }

    [TestMethod]
    public async Task TheTokenARetryGaveUpOnRevokesTheFamilyIfItTurnsUp()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var lost = await host.ExchangeAsync(login.DeviceToken!);
        var retried = await host.ExchangeAsync(login.DeviceToken!);

        // Whoever holds the "lost" answer isn't the launcher that retried.
        await AssertRefusedAsync(host, lost.DeviceToken);
        await AssertRefusedAsync(host, retried.DeviceToken);
    }

    [TestMethod]
    public async Task WithTheRetryWindowAtZeroAnyReuseRevokesTheFamily()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:DeviceTokens:RetryWindow"] = "00:00:00" });
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var replacement = await host.ExchangeAsync(login.DeviceToken!);

        await AssertRefusedAsync(host, login.DeviceToken);
        await AssertRefusedAsync(host, replacement.DeviceToken);
    }

    [TestMethod]
    public async Task TwoExchangesOfOneTokenAtOnceLeaveExactlyOneWorkingToken()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");

        var responses = await Task.WhenAll(host.SessionAsync(login.DeviceToken), host.SessionAsync(login.DeviceToken));

        try
        {
            // The loser of the race is the one allowed retry, so both get an answer. They must not both hold a
            // token that works.
            Assert.IsTrue(responses.All(x => x.StatusCode == HttpStatusCode.OK));

            await using var dbContext = await host.CreateDbContextAsync();

            var tokens = await dbContext.DeviceTokens.ToListAsync();

            Assert.HasCount(3, tokens);
            Assert.AreEqual(1, tokens.Count(x => x.ReplacedById is null && x.RevokedAt is null));
        }
        finally
        {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    // ---- /session: expiry, on the test clock ----

    [TestMethod]
    public async Task ASavedTokenExpiresWhenItGoesUnusedForThirtyDays()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice", "saved");

        host.Time.Advance(TimeSpan.FromDays(30) - JustOver);

        var exchange = await host.ExchangeAsync(login.DeviceToken!);

        host.Time.Advance(TimeSpan.FromDays(30) + JustOver);

        await AssertRefusedAsync(host, exchange.DeviceToken, "30 days after its last use");
    }

    [TestMethod]
    public async Task ASavedFamilyEndsNinetyDaysAfterThePasswordHoweverOftenItIsUsed()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var token = (await host.LoginWithDeviceAsync("alice", "saved")).DeviceToken!;

        // Used every 25 days, so it never idles out: day 25, 50, 75.
        for (var i = 0; i < 3; i++)
        {
            host.Time.Advance(TimeSpan.FromDays(25));

            token = (await host.ExchangeAsync(token)).DeviceToken!;
        }

        // Day 89: still inside both limits.
        host.Time.Advance(TimeSpan.FromDays(14));

        token = (await host.ExchangeAsync(token)).DeviceToken!;

        // Day 90 and a second: one day after the last use, but past the absolute limit.
        host.Time.Advance(TimeSpan.FromDays(1) + JustOver);

        await AssertRefusedAsync(host, token, "90 days after the password was typed");
    }

    [TestMethod]
    public async Task AMemoryFamilyEndsTwelveHoursAfterThePassword()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var token = (await host.LoginWithDeviceAsync("alice", "memory")).DeviceToken!;

        host.Time.Advance(TimeSpan.FromHours(11));

        token = (await host.ExchangeAsync(token)).DeviceToken!;

        host.Time.Advance(TimeSpan.FromHours(1) + JustOver);

        await AssertRefusedAsync(host, token, "an exchange must not extend a memory token past 12 hours");
    }

    [TestMethod]
    public async Task LifetimesComeFromTheSettings()
    {
        using var host = new WebAPIHost(new()
        {
            ["WebAPI:DeviceTokens:SavedIdleLifetime"] = "02:00:00",
            ["WebAPI:DeviceTokens:SavedAbsoluteLifetime"] = "05:00:00",
        });
        await host.StartAsync();

        var idle = (await host.LoginWithDeviceAsync("alice", "saved")).DeviceToken!;
        var busy = (await host.LoginWithDeviceAsync("bob", "saved")).DeviceToken!;

        host.Time.Advance(TimeSpan.FromHours(1.5));
        busy = (await host.ExchangeAsync(busy)).DeviceToken!;

        host.Time.Advance(TimeSpan.FromHours(1.5));
        busy = (await host.ExchangeAsync(busy)).DeviceToken!;

        await AssertRefusedAsync(host, idle, "unused for 3 hours with a 2 hour idle lifetime");

        host.Time.Advance(TimeSpan.FromHours(1.5));
        busy = (await host.ExchangeAsync(busy)).DeviceToken!;

        host.Time.Advance(TimeSpan.FromHours(1));

        await AssertRefusedAsync(host, busy, "5.5 hours after the password with a 5 hour absolute lifetime");
    }

    // ---- /session: refusals ----

    [TestMethod]
    public async Task ABannedAccountIsRefusedAtSessionAndSignedOutOfEveryPc()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var otherPc = await host.LoginWithDeviceAsync("alice");

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.SingleAsync(x => x.Username == "alice");

            alice.LockedUntil = DateTimeOffset.UtcNow.AddDays(1);
            alice.Session = null;

            await dbContext.SaveChangesAsync();
        }

        using (var banned = await host.SessionAsync(login.DeviceToken))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, banned.StatusCode);
            Assert.AreEqual(string.Empty, await banned.Content.ReadAsStringAsync());
        }

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.SingleAsync(x => x.Username == "alice");

            Assert.IsNull(alice.Session, "a banned account must not get a session");

            alice.LockedUntil = null;

            await dbContext.SaveChangesAsync();
        }

        // A ban signs the account out of every PC: the token doesn't work again by itself once the ban is lifted, and
        // neither does the one from another PC. The password does.
        await AssertRefusedAsync(host, login.DeviceToken);
        await AssertRefusedAsync(host, otherPc.DeviceToken);

        using var password = await host.LoginAsync("alice");

        Assert.AreEqual(HttpStatusCode.OK, password.StatusCode);
    }

    [TestMethod]
    public async Task ABannedAccountLearnsNothingFromATokenThatNoLongerWorks()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");

        using (var logout = await host.LogoutAsync(login.DeviceToken))
            Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode);

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.SingleAsync(x => x.Username == "alice");

            alice.LockedUntil = DateTimeOffset.UtcNow.AddDays(1);

            await dbContext.SaveChangesAsync();
        }

        // 401, not 403: a token that doesn't work says nothing about the account.
        await AssertRefusedAsync(host, login.DeviceToken);
    }

    [TestMethod]
    public async Task AnythingThatIsNotATokenIsRefused()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var token = login.DeviceToken!;

        await AssertRefusedAsync(host, null);
        await AssertRefusedAsync(host, string.Empty);
        await AssertRefusedAsync(host, UnknownToken());
        await AssertRefusedAsync(host, token[..^1], "one character short");
        await AssertRefusedAsync(host, token + "A", "one character long");
        await AssertRefusedAsync(host, token + "=", "padding isn't part of a token");
        await AssertRefusedAsync(host, " " + token[1..]);
        await AssertRefusedAsync(host, login.SessionId, "a game session isn't a device token");

        using (var empty = await host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/session", new { }))
            Assert.AreEqual(HttpStatusCode.Unauthorized, empty.StatusCode);

        // None of that touched the real token.
        await host.ExchangeAsync(token);
    }

    [TestMethod]
    public async Task ATokenIsOnlyReadFromTheBody()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var token = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var client = host.CreateClient(WebAPIHost.DefaultAddress);

        using var inQuery = await client.PostAsJsonAsync($"/session?deviceToken={token}", new { });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/session") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Authorization", $"Bearer {token}");
        request.Headers.Add("X-Device-Token", token);

        using var inHeader = await client.SendAsync(request);
        using var asGet = await client.GetAsync("/session");

        Assert.AreEqual(HttpStatusCode.Unauthorized, inQuery.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, inHeader.StatusCode);
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, asGet.StatusCode);
    }

    [TestMethod]
    public async Task ARefusedTokenDoesNotCountTowardsThePasswordLockout()
    {
        // Three wrong passwords would lock this address out of alice.
        using var host = new WebAPIHost(new()
        {
            ["WebAPI:LoginLockout:FailuresPerAddress"] = "3",
            ["WebAPI:LoginLockout:FailuresPerAccount"] = "3",
        });
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");

        using (var logout = await host.LogoutAsync(login.DeviceToken))
            Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode);

        for (var i = 0; i < 10; i++)
        {
            // Alice's own token, now revoked, and one the server never issued.
            await AssertRefusedAsync(host, login.DeviceToken);
            await AssertRefusedAsync(host, UnknownToken());
        }

        using var sameAddress = await host.LoginAsync("alice");
        using var newAddress = await host.LoginAsync("alice", address: "192.0.2.50");

        Assert.AreEqual(HttpStatusCode.OK, sameAddress.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, newAddress.StatusCode);
    }

    // ---- /logout ----

    [TestMethod]
    public async Task LogoutRevokesOneFamily()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var thisPc = await host.LoginWithDeviceAsync("alice");
        var otherPc = await host.LoginWithDeviceAsync("alice");
        var bob = await host.LoginWithDeviceAsync("bob");

        var current = await host.ExchangeAsync(thisPc.DeviceToken!);

        using (var logout = await host.LogoutAsync(current.DeviceToken))
        {
            Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode);
            Assert.AreEqual(string.Empty, await logout.Content.ReadAsStringAsync());
        }

        await AssertRefusedAsync(host, current.DeviceToken);

        await host.ExchangeAsync(otherPc.DeviceToken!);
        await host.ExchangeAsync(bob.DeviceToken!);
    }

    [TestMethod]
    public async Task LogoutEverywhereRevokesEveryFamilyOfTheAccount()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var thisPc = await host.LoginWithDeviceAsync("alice", "memory");
        var otherPc = await host.LoginWithDeviceAsync("alice", "saved");
        var bob = await host.LoginWithDeviceAsync("bob");

        using (var logout = await host.LogoutAsync(thisPc.DeviceToken, everywhere: true))
            Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode);

        await AssertRefusedAsync(host, thisPc.DeviceToken);
        await AssertRefusedAsync(host, otherPc.DeviceToken);

        await host.ExchangeAsync(bob.DeviceToken!);
    }

    [TestMethod]
    public async Task AnOldTokenCanSignOutItsOwnFamilyButNotEveryPc()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var thisPc = await host.LoginWithDeviceAsync("alice");
        var otherPc = await host.LoginWithDeviceAsync("alice");

        var current = await host.ExchangeAsync(thisPc.DeviceToken!);

        // The replaced token asks for "everywhere". Only a token that still works may.
        using (var logout = await host.LogoutAsync(thisPc.DeviceToken, everywhere: true))
            Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode);

        await AssertRefusedAsync(host, current.DeviceToken, "its own family is signed out");

        await host.ExchangeAsync(otherPc.DeviceToken!);
    }

    [TestMethod]
    public async Task LogoutAlwaysAnswersOk()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var login = await host.LoginWithDeviceAsync("alice");
        var client = host.CreateClient(WebAPIHost.DefaultAddress);

        using var unknown = await host.LogoutAsync(UnknownToken(), everywhere: true);
        using var garbage = await host.LogoutAsync("not a token");
        using var missing = await client.PostAsJsonAsync("/logout", new { });
        using var first = await host.LogoutAsync(login.DeviceToken);
        using var again = await host.LogoutAsync(login.DeviceToken);

        foreach (var response in new[] { unknown, garbage, missing, first, again })
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(string.Empty, await response.Content.ReadAsStringAsync());
        }
    }

    // ---- limits ----

    [TestMethod]
    public async Task OneMorePcThanTheCapSignsOutTheOneUnusedLongest()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:DeviceTokens:MaxPerAccount"] = "2" });
        await host.StartAsync();

        var first = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        host.Time.Advance(TimeSpan.FromMinutes(1));

        var second = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        host.Time.Advance(TimeSpan.FromMinutes(1));

        // The first PC plays, so the second is now the one that has gone unused longest.
        first = (await host.ExchangeAsync(first)).DeviceToken!;

        host.Time.Advance(TimeSpan.FromMinutes(1));

        var third = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var bob = (await host.LoginWithDeviceAsync("bob")).DeviceToken!;

        await AssertRefusedAsync(host, second, "the cap signs out the PC unused longest");

        await host.ExchangeAsync(first);
        await host.ExchangeAsync(third);
        await host.ExchangeAsync(bob);
    }

    [TestMethod]
    public async Task ExpiredFamiliesDoNotCountTowardsTheCap()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:DeviceTokens:MaxPerAccount"] = "2" });
        await host.StartAsync();

        await host.LoginWithDeviceAsync("alice", "memory");

        var saved = (await host.LoginWithDeviceAsync("alice", "saved")).DeviceToken!;

        host.Time.Advance(TimeSpan.FromHours(13));

        // The memory family has expired, so this is the second PC, not the third.
        var another = (await host.LoginWithDeviceAsync("alice", "saved")).DeviceToken!;

        await host.ExchangeAsync(saved);
        await host.ExchangeAsync(another);
    }

    [TestMethod]
    public async Task SessionAndLogoutAreRateLimitedPerAddress()
    {
        using var host = new WebAPIHost(new()
        {
            ["WebAPI:RateLimits:SessionPerMinute"] = "2",
            ["WebAPI:RateLimits:LogoutPerMinute"] = "2",
        });
        await host.StartAsync();

        var token = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        for (var i = 0; i < 2; i++)
        {
            await AssertRefusedAsync(host, UnknownToken());

            using var logout = await host.LogoutAsync(UnknownToken());

            Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode);
        }

        using var limitedSession = await host.SessionAsync(token);
        using var limitedLogout = await host.LogoutAsync(token);

        Assert.AreEqual(TooManyRequests, limitedSession.StatusCode);
        Assert.IsNotNull(limitedSession.Headers.RetryAfter?.Delta);
        Assert.AreEqual(TooManyRequests, limitedLogout.StatusCode);

        // A rate-limited request did nothing: the token still works from another address.
        await host.ExchangeAsync(token, address: "198.51.100.99");
    }

    /// <summary>
    /// The test host has no body size limit to enforce (Kestrel does that), so this checks what each endpoint
    /// declares, the same way for <c>/login</c> as for the two new ones.
    /// </summary>
    [TestMethod]
    public async Task SessionAndLogoutDeclareTheFourKibibyteBodyLimit()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();

        foreach (var route in new[] { "/login", "/session", "/logout" })
        {
            var endpoint = endpoints.Single(x => x.RoutePattern.RawText == route);

            Assert.AreEqual(4096, endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize, route);
            Assert.IsNotNull(endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>(), route);
        }
    }

    // ---- the off switch ----

    [TestMethod]
    public async Task TurnedOffLoginIssuesNothingAndSessionIsNotFound()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:DeviceTokens:Enabled"] = "false" });
        await host.StartAsync();

        var client = host.CreateClient(WebAPIHost.DefaultAddress);

        // "device" is ignored, even a value that would otherwise be a bad request: the answer is the old one.
        foreach (var device in new[] { "saved", "memory", "forever" })
        {
            using var login = await client.PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password, device, label = new string('x', 100) });

            Assert.AreEqual(HttpStatusCode.OK, login.StatusCode);
            Assert.MatchesRegex(new Regex("^\\{\"sessionId\":\"[0-9a-f]{32}\",\"launchArguments\":\"[^\"]+\"\\}$"), await login.Content.ReadAsStringAsync());
        }

        using var session = await host.SessionAsync(UnknownToken());
        using var logout = await host.LogoutAsync(UnknownToken());

        Assert.AreEqual(HttpStatusCode.NotFound, session.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode);

        await using var dbContext = await host.CreateDbContextAsync();

        Assert.AreEqual(0, await dbContext.DeviceTokens.CountAsync());
    }

    [TestMethod]
    [DataRow("WebAPI:DeviceTokens:MaxPerAccount", "0")]
    [DataRow("WebAPI:DeviceTokens:MemoryLifetime", "00:00:00")]
    [DataRow("WebAPI:DeviceTokens:SavedIdleLifetime", "-1.00:00:00")]
    [DataRow("WebAPI:DeviceTokens:RetryWindow", "-00:00:01")]
    public void SettingsThatWouldSwitchItOffByAccidentRefuseToStart(string setting, string value)
    {
        using var host = new WebAPIHost(new() { [setting] = value });

        var exception = Assert.Throws<Exception>(() => host.CreateClient());

        Assert.Contains("WebAPI:DeviceTokens needs lifetimes above zero", exception.ToString());
    }

    [TestMethod]
    public async Task TurnedOffATokenIssuedEarlierIsNotExchangedButCanStillSignOut()
    {
        // One database, two hosts: device tokens on, then off.
        using var on = new WebAPIHost();
        await on.StartAsync();

        var token = (await on.LoginWithDeviceAsync("alice")).DeviceToken!;

        using var offHost = on.WithWebHostBuilder(builder => builder.UseSetting("WebAPI:DeviceTokens:Enabled", "false"));
        using var off = offHost.CreateClient();

        using (var session = await off.PostAsJsonAsync("/session", new { deviceToken = token }))
            Assert.AreEqual(HttpStatusCode.NotFound, session.StatusCode);

        using (var logout = await off.PostAsJsonAsync("/logout", new { deviceToken = token }))
            Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode);

        // Turned back on, the PC that signed out stays signed out.
        await AssertRefusedAsync(on, token);
    }

    // ---- logs ----

    [TestMethod]
    public async Task NoLogLineContainsATokenOrItsHash()
    {
        using var host = new WebAPIHost(captureLogs: true);
        await host.StartAsync();

        var secrets = new List<string>();

        string Track(string? token)
        {
            Assert.IsNotNull(token);

            secrets.Add(token);

            return token;
        }

        // Every path that handles a token: issue, exchange, retry, reuse, expiry, ban, logout, and each refusal.
        var first = Track((await host.LoginWithDeviceAsync("alice", "saved", label: "Study PC")).DeviceToken);
        var second = Track((await host.ExchangeAsync(first)).DeviceToken);
        var retried = Track((await host.ExchangeAsync(first)).DeviceToken);

        await AssertRefusedAsync(host, second);
        await AssertRefusedAsync(host, retried);
        await AssertRefusedAsync(host, first);

        var memory = Track((await host.LoginWithDeviceAsync("alice", "memory")).DeviceToken);
        var other = Track((await host.LoginWithDeviceAsync("alice", "saved")).DeviceToken);
        var bob = Track((await host.LoginWithDeviceAsync("bob", "saved")).DeviceToken);

        (await host.LogoutAsync(other)).Dispose();
        (await host.LogoutAsync(memory, everywhere: true)).Dispose();

        await AssertRefusedAsync(host, memory);
        await AssertRefusedAsync(host, Track(UnknownToken()));
        await AssertRefusedAsync(host, Track(bob + "x"));

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var user = await dbContext.Users.SingleAsync(x => x.Username == "bob");

            user.LockedUntil = DateTimeOffset.UtcNow.AddDays(1);

            await dbContext.SaveChangesAsync();
        }

        using (var banned = await host.SessionAsync(bob))
            Assert.AreEqual(HttpStatusCode.Forbidden, banned.StatusCode);

        var expiring = Track((await host.LoginWithDeviceAsync("alice", "memory")).DeviceToken);

        host.Time.Advance(TimeSpan.FromHours(13));

        await AssertRefusedAsync(host, expiring);

        // A request that isn't even valid JSON for the model.
        using (var malformed = await host.CreateClient(WebAPIHost.DefaultAddress).PostAsync("/session", new StringContent($"{{\"deviceToken\":\"{bob}\",", Encoding.UTF8, "application/json")))
            Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);

        // Looked up before the purge: the banned account was signed out, and the purge deletes revoked tokens.
        Guid bannedFamily;

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var hash = SHA256.HashData(Encoding.ASCII.GetBytes(bob));

            bannedFamily = await dbContext.DeviceTokens.Where(x => x.TokenHash == hash).Select(x => x.FamilyId).SingleAsync();
        }

        await host.PurgeAsync();

        var entries = host.Logs!.Entries;
        var log = string.Join('\n', entries);

        // The capture works, and holds the lines this is about.
        Assert.Contains("Device token exchanged for a session.", log);
        Assert.Contains("Device token reused after it was replaced", log);
        Assert.IsTrue(entries.Any(x => x.Contains("Request starting") && x.Contains("/session")), "ASP.NET Core's own request lines are captured too");
        Assert.IsTrue(entries.Any(x => x.StartsWith("Debug Microsoft.AspNetCore", StringComparison.Ordinal)), "down to debug level");

        Assert.Contains(bannedFamily.ToString(), log, "log lines name the family instead");

        foreach (var secret in secrets)
        {
            var hash = SHA256.HashData(Encoding.ASCII.GetBytes(secret));

            string[] forms =
            [
                secret,
                Convert.ToHexString(hash),
                Convert.ToBase64String(hash),
                Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            ];

            foreach (var form in forms)
            {
                var leak = entries.FirstOrDefault(x => x.Contains(form, StringComparison.OrdinalIgnoreCase));

                Assert.IsNull(leak, "a log line holds a device token or its hash");
            }
        }
    }

    // ---- the daily purge ----

    [TestMethod]
    public async Task ThePurgeDeletesOnlyTokensThatCanNeverWorkAgain()
    {
        // Replaced tokens remembered for as long as a family can last, so this is about the other three kinds.
        using var host = new WebAPIHost(new() { ["WebAPI:DeviceTokens:ReplacedRetention"] = "90.00:00:00" });
        await host.StartAsync();

        // A family that stays in use: one current token, and two replaced ones kept as tripwires.
        var live = (await host.LoginWithDeviceAsync("alice", "saved")).DeviceToken!;
        var liveOld = live;

        live = (await host.ExchangeAsync(live)).DeviceToken!;
        live = (await host.ExchangeAsync(live)).DeviceToken!;

        // Signed out: 2 rows. Idled out: 1 row. Past its absolute limit: 2 rows.
        var signedOut = (await host.ExchangeAsync((await host.LoginWithDeviceAsync("alice", "saved")).DeviceToken!)).DeviceToken!;
        var memory = (await host.ExchangeAsync((await host.LoginWithDeviceAsync("bob", "memory")).DeviceToken!)).DeviceToken!;

        (await host.LogoutAsync(signedOut)).Dispose();

        Assert.AreEqual(2, await host.PurgeAsync(), "only the signed-out family goes at first");

        host.Time.Advance(TimeSpan.FromHours(13));

        var idle = (await host.LoginWithDeviceAsync("bob", "saved")).DeviceToken!;

        Assert.AreEqual(2, await host.PurgeAsync(), "the memory family is past its absolute limit");

        host.Time.Advance(TimeSpan.FromDays(29));

        live = (await host.ExchangeAsync(live)).DeviceToken!;

        host.Time.Advance(TimeSpan.FromDays(2));

        Assert.AreEqual(1, await host.PurgeAsync(), "bob's saved token idled out");
        Assert.AreEqual(0, await host.PurgeAsync());

        await using (var dbContext = await host.CreateDbContextAsync())
            Assert.AreEqual(4, await dbContext.DeviceTokens.CountAsync(), "the live family keeps its replaced tokens");

        await AssertRefusedAsync(host, memory);
        await AssertRefusedAsync(host, idle);

        // The oldest token of the live family is still a tripwire: reusing it revokes the family.
        await AssertRefusedAsync(host, liveOld);
        await AssertRefusedAsync(host, live);

        Assert.AreEqual(4, await host.PurgeAsync());

        host.Time.Advance(TimeSpan.FromDays(90));

        Assert.AreEqual(0, await host.PurgeAsync());
    }

    [TestMethod]
    public async Task DeletingAnAccountDeletesItsTokens()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        await host.LoginWithDeviceAsync("alice");

        var bob = (await host.LoginWithDeviceAsync("bob")).DeviceToken!;

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            dbContext.Users.Remove(await dbContext.Users.SingleAsync(x => x.Username == "alice"));

            await dbContext.SaveChangesAsync();

            Assert.AreEqual(1, await dbContext.DeviceTokens.CountAsync());
        }

        await host.ExchangeAsync(bob);
    }
}
