using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Database;
using Sanctuary.Database.Entities;
using Sanctuary.WebAPI.Options;
using Sanctuary.WebAPI.Security;

namespace Sanctuary.WebAPI.Tests;

/// <summary>
/// How device tokens end other than by a logout: a replaced token is forgotten after
/// <see cref="DeviceTokenOptions.ReplacedRetention"/>, one sign-in holds at most
/// <see cref="DeviceTokenOptions.MaxFamilyTokens"/>, the purge works in batches, and a ban or a password sign-in that asks
/// for it signs the account out of every PC.
/// </summary>
[TestClass]
public class DeviceTokenRevocationTests
{
    /// <summary>A retention shorter than a saved token's 30 idle days, so a family can outlive what it forgets.</summary>
    private static Dictionary<string, string?> FourteenDays() => new() { ["WebAPI:DeviceTokens:ReplacedRetention"] = "14.00:00:00" };

    private static async Task AssertRefusedAsync(WebAPIHost host, string? deviceToken, string? because = null)
    {
        using var response = await host.SessionAsync(deviceToken);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, because);
    }

    private static async Task<int> CountTokensAsync(WebAPIHost host)
    {
        await using var dbContext = await host.CreateDbContextAsync();

        return await dbContext.DeviceTokens.CountAsync();
    }

    private static Task<HttpResponseMessage> LoginAsync(WebAPIHost host, object body)
    {
        return host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/login", body);
    }

    private static async Task SetBanAsync(WebAPIHost host, string username, DateTimeOffset? lockedUntil)
    {
        await using var dbContext = await host.CreateDbContextAsync();

        var user = await dbContext.Users.SingleAsync(x => x.Username == username);

        user.LockedUntil = lockedUntil;

        await dbContext.SaveChangesAsync();
    }

    // ---- replaced tokens are forgotten ----

    [TestMethod]
    public async Task WithinTheRetentionAnOldTokenStillRevokesItsSignIn()
    {
        using var host = new WebAPIHost(FourteenDays());
        await host.StartAsync();

        var first = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var second = (await host.ExchangeAsync(first)).DeviceToken!;

        host.Time.Advance(TimeSpan.FromDays(13));

        Assert.AreEqual(0, await host.PurgeAsync(), "13 days after it was replaced, the old token is still remembered");
        Assert.AreEqual(2, await CountTokensAsync(host));

        await AssertRefusedAsync(host, first);
        await AssertRefusedAsync(host, second, "the old token came back, so its whole sign-in is revoked");
    }

    [TestMethod]
    public async Task AfterTheRetentionAnOldTokenIsForgottenAndRevokesNothing()
    {
        using var host = new WebAPIHost(FourteenDays());
        await host.StartAsync();

        var first = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var second = (await host.ExchangeAsync(first)).DeviceToken!;

        host.Time.Advance(TimeSpan.FromDays(14) + TimeSpan.FromMinutes(1));

        Assert.AreEqual(1, await host.PurgeAsync(), "the replaced token, and only it");
        Assert.AreEqual(1, await CountTokensAsync(host));

        await AssertRefusedAsync(host, first, "an unknown token now");

        await host.ExchangeAsync(second);
    }

    [TestMethod]
    public async Task TheRetentionCountsFromWhenATokenWasReplacedNotFromWhenItWasIssued()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        // Issued on day 0, replaced on day 20: on day 21 it was replaced a day ago.
        var first = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        host.Time.Advance(TimeSpan.FromDays(20));

        var second = (await host.ExchangeAsync(first)).DeviceToken!;

        host.Time.Advance(TimeSpan.FromDays(1));

        Assert.AreEqual(0, await host.PurgeAsync());

        await AssertRefusedAsync(host, first);
        await AssertRefusedAsync(host, second, "still remembered, so it still revokes");
    }

    [TestMethod]
    public async Task TheTokenARetryGaveUpOnIsForgottenToo()
    {
        using var host = new WebAPIHost(FourteenDays());
        await host.StartAsync();

        // The answer to the first exchange is lost, so the launcher sends its old token once more: the replacement it
        // never received is replaced in turn, and was never used.
        var first = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        await host.ExchangeAsync(first);

        var current = (await host.ExchangeAsync(first)).DeviceToken!;

        Assert.AreEqual(3, await CountTokensAsync(host));

        host.Time.Advance(TimeSpan.FromDays(15));

        Assert.AreEqual(2, await host.PurgeAsync());

        await host.ExchangeAsync(current);
    }

    [TestMethod]
    public async Task TheRetentionComesFromTheSettings()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:DeviceTokens:ReplacedRetention"] = "2.00:00:00" });
        await host.StartAsync();

        var first = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        await host.ExchangeAsync(first);

        host.Time.Advance(TimeSpan.FromDays(1));

        Assert.AreEqual(0, await host.PurgeAsync());

        host.Time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));

        Assert.AreEqual(1, await host.PurgeAsync());
    }

    [TestMethod]
    public async Task AReusedTokenAlsoEndsTheGameSessionJustHandedOut()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var first = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var second = (await host.ExchangeAsync(first)).DeviceToken!;

        // The newest exchange leaves a game session waiting for the Login server...
        await host.ExchangeAsync(second);

        await using (var dbContext = await host.CreateDbContextAsync())
            Assert.IsNotNull((await dbContext.Users.AsNoTracking().SingleAsync(x => x.Username == "alice")).Session);

        // ...and then an old token comes back: two parties hold the chain, so that session goes with the family.
        await AssertRefusedAsync(host, first);

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.AsNoTracking().SingleAsync(x => x.Username == "alice");

            Assert.IsNull(alice.Session);
            Assert.IsNull(alice.SessionCreated);
        }
    }

    // ---- the purge works in batches ----

    [TestMethod]
    public async Task ThePurgeDeletesMoreThanOneBatchAndLeavesLiveTokensAlone()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var live = (await host.LoginWithDeviceAsync("bob")).DeviceToken!;
        var revoked = 2 * DeviceTokenStore.PurgeBatchSize + 10;

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.SingleAsync(x => x.Username == "alice");
            var now = host.Time.GetUtcNow().UtcDateTime;

            for (var i = 0; i < revoked; i++)
            {
                dbContext.DeviceTokens.Add(new DbDeviceToken
                {
                    UserId = alice.Id,
                    TokenHash = RandomNumberGenerator.GetBytes(32),
                    FamilyId = Guid.NewGuid(),
                    Kind = DeviceTokenKind.Saved,
                    Created = now,
                    IdleExpires = now.AddDays(30),
                    AbsoluteExpires = now.AddDays(90),
                    RevokedAt = now
                });
            }

            await dbContext.SaveChangesAsync();
        }

        Assert.AreEqual(revoked, await host.PurgeAsync());
        Assert.AreEqual(1, await CountTokensAsync(host));
        Assert.AreEqual(0, await host.PurgeAsync());

        await host.ExchangeAsync(live);
    }

    // ---- one sign-in holds only so many tokens ----

    [TestMethod]
    public async Task ASignInThatHoldsTheMostTokensWaitsAndKeepsItsToken()
    {
        var settings = FourteenDays();
        settings["WebAPI:DeviceTokens:MaxFamilyTokens"] = "3";

        using var host = new WebAPIHost(settings);
        await host.StartAsync();

        var token = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        token = (await host.ExchangeAsync(token)).DeviceToken!;
        token = (await host.ExchangeAsync(token)).DeviceToken!;

        Assert.AreEqual(3, await CountTokensAsync(host));

        using (var waiting = await host.SessionAsync(token))
        {
            Assert.AreEqual((HttpStatusCode)429, waiting.StatusCode);
            Assert.AreEqual(TimeSpan.FromDays(14), waiting.Headers.RetryAfter?.Delta, "when the oldest replaced token is forgotten");
            Assert.AreEqual(string.Empty, await waiting.Content.ReadAsStringAsync());
        }

        Assert.AreEqual(3, await CountTokensAsync(host), "nothing was replaced");

        // Another PC of the same account is its own sign-in, and a password sign-in always works.
        await host.ExchangeAsync((await host.LoginWithDeviceAsync("alice")).DeviceToken!);

        // Once the oldest are forgotten there is room again, and the token that waited still works. The purge need
        // not have run: what is past the retention no longer counts.
        host.Time.Advance(TimeSpan.FromDays(15));

        await host.ExchangeAsync(token);
    }

    // ---- a ban signs the account out of every PC ----

    [TestMethod]
    public async Task ABannedPasswordSignInSignsTheAccountOutOfEveryPc()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var alice = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var bob = (await host.LoginWithDeviceAsync("bob")).DeviceToken!;

        await SetBanAsync(host, "alice", DateTimeOffset.UtcNow.AddDays(1));

        using (var banned = await host.LoginAsync("alice"))
            Assert.AreEqual(HttpStatusCode.Forbidden, banned.StatusCode);

        await SetBanAsync(host, "alice", null);

        await AssertRefusedAsync(host, alice, "the ban ended, and the saved sign-in did not come back by itself");

        await host.ExchangeAsync(bob);
    }

    [TestMethod]
    public async Task TheStaffBanHelperRevokesEveryTokenOfThatAccountOnly()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var first = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var second = (await host.ExchangeAsync((await host.LoginWithDeviceAsync("alice", "memory")).DeviceToken!)).DeviceToken!;
        var bob = (await host.LoginWithDeviceAsync("bob")).DeviceToken!;

        // What "!mod ban" calls in the Gateway (ModChatCommand), with the database it has there.
        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.SingleAsync(x => x.Username == "alice");

            Assert.AreEqual(3, DeviceTokenRevocation.RevokeAll(dbContext, alice.Id, host.Time.GetUtcNow().UtcDateTime));
            Assert.AreEqual(0, DeviceTokenRevocation.RevokeAll(dbContext, alice.Id, host.Time.GetUtcNow().UtcDateTime));
        }

        await AssertRefusedAsync(host, first);
        await AssertRefusedAsync(host, second);

        await host.ExchangeAsync(bob);
    }

    // ---- a password sign-in can sign out every other PC ----

    [TestMethod]
    public async Task APasswordSignInThatAsksSignsOutEveryOtherPc()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var oldPc = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var lostPc = (await host.ExchangeAsync((await host.LoginWithDeviceAsync("alice")).DeviceToken!)).DeviceToken!;
        var bob = (await host.LoginWithDeviceAsync("bob")).DeviceToken!;

        DeviceLoginBody? body;

        using (var response = await LoginAsync(host, new { username = "alice", password = WebAPIHost.Password, device = "saved", signOutOthers = true }))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

            body = await response.Content.ReadFromJsonAsync<DeviceLoginBody>();
        }

        await AssertRefusedAsync(host, oldPc);
        await AssertRefusedAsync(host, lostPc);

        await host.ExchangeAsync(body!.DeviceToken!);
        await host.ExchangeAsync(bob);
    }

    [TestMethod]
    public async Task SigningOutOthersNeedsTheRightPassword()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var pc = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        using (var response = await LoginAsync(host, new { username = "alice", password = "wrong-password", signOutOthers = true }))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);

        await host.ExchangeAsync(pc);
    }

    [TestMethod]
    public async Task SigningOutOthersWorksWithNoDeviceAndWithoutItNothingIsRevoked()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var pc = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        // An ordinary password sign-in, with or without a device, leaves the other PCs signed in.
        (await host.LoginAsync("alice")).Dispose();
        await host.LoginWithDeviceAsync("alice");

        pc = (await host.ExchangeAsync(pc)).DeviceToken!;

        using (var response = await LoginAsync(host, new { username = "alice", password = WebAPIHost.Password, signOutOthers = true }))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

            var body = await response.Content.ReadFromJsonAsync<DeviceLoginBody>();

            Assert.IsNull(body!.DeviceToken, "no device was asked for");
        }

        await AssertRefusedAsync(host, pc);

        await using var dbContext = await host.CreateDbContextAsync();

        Assert.IsFalse(await dbContext.DeviceTokens.AnyAsync(x => x.RevokedAt == null), "every token of the account is revoked");
    }

    [TestMethod]
    public async Task SigningOutOthersAndTheBanRuleWorkWithDeviceTokensTurnedOff()
    {
        // One database, two hosts: device tokens on, then off.
        using var on = new WebAPIHost();
        await on.StartAsync();

        var alice = (await on.LoginWithDeviceAsync("alice")).DeviceToken!;
        var bob = (await on.LoginWithDeviceAsync("bob")).DeviceToken!;

        using var offHost = on.WithWebHostBuilder(builder => builder.UseSetting("WebAPI:DeviceTokens:Enabled", "false"));
        using var off = offHost.CreateClient();

        using (var response = await off.PostAsJsonAsync("/login", new { username = "alice", password = WebAPIHost.Password, device = "saved", signOutOthers = true }))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsNull((await response.Content.ReadFromJsonAsync<DeviceLoginBody>())!.DeviceToken, "off: no token is handed out");
        }

        await SetBanAsync(on, "bob", DateTimeOffset.UtcNow.AddDays(1));

        using (var banned = await off.PostAsJsonAsync("/login", new { username = "bob", password = WebAPIHost.Password }))
            Assert.AreEqual(HttpStatusCode.Forbidden, banned.StatusCode);

        await SetBanAsync(on, "bob", null);

        // Turned on again, neither sign-in has come back.
        await AssertRefusedAsync(on, alice);
        await AssertRefusedAsync(on, bob);
    }

    [TestMethod]
    public async Task ATokenFromBeforeABanThatRanOutUnseenIsRefusedAndTheAccountSignedOut()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var pc = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var otherPc = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        // A ban set straight in the database that ended before anyone tried a token or the password: the game servers
        // have not cleared it yet. (The ban check reads the real clock, and tokens are stamped by the host's, which
        // is put back here so that they are from before the ban's end.)
        await using (var dbContext = await host.CreateDbContextAsync())
        {
            await dbContext.DeviceTokens.ExecuteUpdateAsync(x => x.SetProperty(t => t.Created, DateTime.UtcNow.AddHours(-2)));
        }

        await SetBanAsync(host, "alice", DateTimeOffset.UtcNow.AddHours(-1));

        await AssertRefusedAsync(host, pc, "issued before the ban ended");
        await AssertRefusedAsync(host, otherPc, "and the whole account is signed out");

        // The password works, and a token made after the ban is not affected by the stale ban time.
        var fresh = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        await host.ExchangeAsync(fresh);
    }

    [TestMethod]
    public async Task ABannedAccountCannotSignOutOthersButIsSignedOutAnyway()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var pc = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;

        await SetBanAsync(host, "alice", DateTimeOffset.UtcNow.AddDays(1));

        using (var response = await LoginAsync(host, new { username = "alice", password = WebAPIHost.Password, device = "saved", signOutOthers = true }))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.AreEqual(string.Empty, await response.Content.ReadAsStringAsync());
        }

        await SetBanAsync(host, "alice", null);

        await AssertRefusedAsync(host, pc);
    }

    // ---- settings ----

    [TestMethod]
    public void DeviceTokensAreOffUntilTheyAreTurnedOn()
    {
        Assert.IsFalse(new DeviceTokenOptions().Enabled);
        Assert.AreEqual(new DeviceTokenOptions().SavedIdleLifetime, new DeviceTokenOptions().ReplacedRetention,
            "a copy traded first is caught for as long as the player's own token would have worked");
        Assert.AreEqual(900, new DeviceTokenOptions().MaxFamilyTokens);
    }

    [TestMethod]
    [DataRow("WebAPI:DeviceTokens:ReplacedRetention", "00:00:00")]
    [DataRow("WebAPI:DeviceTokens:ReplacedRetention", "00:00:30")]
    [DataRow("WebAPI:DeviceTokens:ReplacedRetention", "366.00:00:00")]
    [DataRow("WebAPI:DeviceTokens:MaxFamilyTokens", "1")]
    public void SettingsThatWouldBreakRememberingReplacedTokensRefuseToStart(string setting, string value)
    {
        using var host = new WebAPIHost(new() { [setting] = value });

        var exception = Assert.Throws<Exception>(() => host.CreateClient());

        Assert.Contains("WebAPI:DeviceTokens needs lifetimes above zero", exception.ToString());
    }
}
