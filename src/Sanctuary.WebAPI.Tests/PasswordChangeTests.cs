using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Database.Entities;

using BC = BCrypt.Net.BCrypt;

namespace Sanctuary.WebAPI.Tests;

/// <summary>
/// <c>POST /password</c> (docs/webapi.md, "Contract for the launcher"): the old password proves who asks, as at
/// <c>/login</c>, with the same lockout; the new one is held to registration's rules; and the account is signed out
/// everywhere afterwards.
/// </summary>
[TestClass]
public class PasswordChangeTests
{
    private const string NewPassword = "brand-new-pass";

    private static Dictionary<string, string?> Lockout(int perAddress = 3) => new()
    {
        ["WebAPI:LoginLockout:FailuresPerAddress"] = perAddress.ToString(),
        ["WebAPI:LoginLockout:FailuresPerAccount"] = "1000",
        ["WebAPI:LoginLockout:BaseLockout"] = "00:01:00",
        ["WebAPI:LoginLockout:MaxLockout"] = "00:04:00",
        ["WebAPI:LoginLockout:AccountWindow"] = "00:15:00",
    };

    private static Task<HttpResponseMessage> ChangeAsync(WebAPIHost host, string username, string oldPassword, string newPassword = NewPassword, string address = WebAPIHost.DefaultAddress)
    {
        return host.CreateClient(address).PostAsJsonAsync("/password", new { username, oldPassword, newPassword });
    }

    private static async Task<string> PasswordHashOfAsync(WebAPIHost host, string username)
    {
        await using var dbContext = await host.CreateDbContextAsync();

        return (await dbContext.Users.AsNoTracking().SingleAsync(x => x.Username == username)).Password;
    }

    private static async Task AssertSignedInAsync(WebAPIHost host, string username, string password)
    {
        using var response = await host.LoginAsync(username, password);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"{username} should sign in");
    }

    private static async Task AssertNotSignedInAsync(WebAPIHost host, string username, string password)
    {
        using var response = await host.LoginAsync(username, password);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, $"{username} should be refused");
    }

    /// <summary>A live saved token for the account, put straight into the database: a host with device tokens off can't make one.</summary>
    private static async Task AddLiveTokenAsync(WebAPIHost host, string username)
    {
        await using var dbContext = await host.CreateDbContextAsync();

        var user = await dbContext.Users.SingleAsync(x => x.Username == username);

        dbContext.DeviceTokens.Add(new DbDeviceToken
        {
            UserId = user.Id,
            TokenHash = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
            FamilyId = Guid.NewGuid(),
            Kind = DeviceTokenKind.Saved,
            Created = DateTime.UtcNow,
            LastUsed = DateTime.UtcNow,
            IdleExpires = DateTime.UtcNow.AddDays(30),
            AbsoluteExpires = DateTime.UtcNow.AddDays(90),
        });

        await dbContext.SaveChangesAsync();
    }

    private static async Task<int> LiveTokensAsync(WebAPIHost host, string username)
    {
        await using var dbContext = await host.CreateDbContextAsync();

        return await dbContext.DeviceTokens.CountAsync(x => x.User.Username == username && x.RevokedAt == null);
    }

    // ---- the change ----

    [TestMethod]
    public async Task TheNewPasswordWorksAndTheOldOneDoesNot()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var response = await ChangeAsync(host, "alice", WebAPIHost.Password);

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.AreEqual(0, (await response.Content.ReadAsByteArrayAsync()).Length, "no body to leak anything");

        await AssertNotSignedInAsync(host, "alice", WebAPIHost.Password);
        await AssertSignedInAsync(host, "alice", NewPassword);
    }

    [TestMethod]
    public async Task OnlyThatAccountChanges()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var bobBefore = await PasswordHashOfAsync(host, "bob");

        (await ChangeAsync(host, "alice", WebAPIHost.Password)).Dispose();

        Assert.AreEqual(bobBefore, await PasswordHashOfAsync(host, "bob"));

        await AssertSignedInAsync(host, "bob", WebAPIHost.Password);
    }

    [TestMethod]
    public async Task TheNewPasswordIsHashedWithBcryptAtRegistrationsCost()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        (await ChangeAsync(host, "alice", WebAPIHost.Password)).Dispose();

        var hash = await PasswordHashOfAsync(host, "alice");

        Assert.DoesNotContain(NewPassword, hash);
        Assert.IsTrue(BC.Verify(NewPassword, hash));
        // BC.GenerateSalt(), as /register hashes: the library's default work factor.
        Assert.StartsWith("$2a$11$", hash);
    }

    [TestMethod]
    public async Task TrailingSpacesInTheNameStillFindTheAccount()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var response = await ChangeAsync(host, "alice  ", WebAPIHost.Password);

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode, "launchers send what was typed, as at /login");

        await AssertSignedInAsync(host, "alice", NewPassword);
    }

    [TestMethod]
    public async Task AGameSessionAlreadyHandedOutIsCleared()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        (await host.LoginAsync("alice")).Dispose();

        await using (var before = await host.CreateDbContextAsync())
        {
            var user = await before.Users.AsNoTracking().SingleAsync(x => x.Username == "alice");

            Assert.IsNotNull(user.Session);
            Assert.IsNotNull(user.SessionCreated);
        }

        (await ChangeAsync(host, "alice", WebAPIHost.Password)).Dispose();

        await using var after = await host.CreateDbContextAsync();

        var changed = await after.Users.AsNoTracking().SingleAsync(x => x.Username == "alice");

        Assert.IsNull(changed.Session, "a session made with the old password must not start a game");
        Assert.IsNull(changed.SessionCreated);
    }

    // ---- signed out everywhere ----

    [TestMethod]
    public async Task EveryDeviceTokenOfTheAccountIsDeadAfterwardsAndOtherAccountsAreUntouched()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        // Two PCs, one of them already traded its token once: two families, three live-or-replaced tokens.
        var memory = (await host.LoginWithDeviceAsync("alice", "memory")).DeviceToken!;
        var saved = (await host.LoginWithDeviceAsync("alice", "saved")).DeviceToken!;
        var savedNewer = (await host.ExchangeAsync(saved)).DeviceToken!;
        var bob = (await host.LoginWithDeviceAsync("bob", "saved")).DeviceToken!;

        using var response = await ChangeAsync(host, "alice", WebAPIHost.Password);

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);

        foreach (var token in new[] { memory, saved, savedNewer })
        {
            using var refused = await host.SessionAsync(token);

            Assert.AreEqual(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.AsNoTracking().SingleAsync(x => x.Username == "alice");

            Assert.AreEqual(0, await dbContext.DeviceTokens.CountAsync(x => x.UserId == alice.Id && x.RevokedAt == null), "no live token left");
        }

        await host.ExchangeAsync(bob);
    }

    [TestMethod]
    public async Task ATokenMadeByTheNewPasswordWorks()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var old = (await host.LoginWithDeviceAsync("alice", "saved")).DeviceToken!;

        (await ChangeAsync(host, "alice", WebAPIHost.Password)).Dispose();

        using var login = await host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/login", new { username = "alice", password = NewPassword, device = "saved" });
        var body = await login.Content.ReadFromJsonAsync<DeviceLoginBody>();

        Assert.IsNotNull(body?.DeviceToken);

        await host.ExchangeAsync(body.DeviceToken);

        using var refused = await host.SessionAsync(old);

        Assert.AreEqual(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [TestMethod]
    public async Task ItWorksWithDeviceTokensTurnedOffAndStillSignsOutWhatExists()
    {
        // Tokens made while they were on, then the switch turned off: the change still revokes them, so turning the
        // switch back on doesn't bring them back.
        using var host = new WebAPIHost(new() { ["WebAPI:DeviceTokens:Enabled"] = "false" });
        await host.StartAsync();

        await AddLiveTokenAsync(host, "alice");
        await AddLiveTokenAsync(host, "bob");

        using var response = await ChangeAsync(host, "alice", WebAPIHost.Password);

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.AreEqual(0, await LiveTokensAsync(host, "alice"));
        Assert.AreEqual(1, await LiveTokensAsync(host, "bob"));

        await AssertSignedInAsync(host, "alice", NewPassword);
    }

    // ---- the old password, throttle and lockout: /login's ----

    [TestMethod]
    public async Task AWrongOldPasswordIsRefusedAndChangesNothing()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var token = (await host.LoginWithDeviceAsync("alice")).DeviceToken!;
        var before = await PasswordHashOfAsync(host, "alice");

        using var response = await ChangeAsync(host, "alice", "wrong-password");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(before, await PasswordHashOfAsync(host, "alice"));

        await AssertSignedInAsync(host, "alice", WebAPIHost.Password);
        await host.ExchangeAsync(token);
    }

    [TestMethod]
    public async Task AWrongPasswordAndAnUnknownNameAreAnsweredAlike()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var wrongPassword = await ChangeAsync(host, "alice", "wrong-password");
        using var unknown = await ChangeAsync(host, "nobody", "wrong-password");

        Assert.AreEqual(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.AreEqual(await unknown.Content.ReadAsStringAsync(), await wrongPassword.Content.ReadAsStringAsync());
    }

    [TestMethod]
    [DataRow(" alice")]
    [DataRow("alic\u00e9")]
    [DataRow("ali ce")]
    public async Task ANameRegistrationWouldRefuseIsAnsweredLikeAnUnknownOne(string username)
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var response = await ChangeAsync(host, username, WebAPIHost.Password);
        using var unknown = await ChangeAsync(host, "nobody", WebAPIHost.Password);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(await unknown.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task WrongOldPasswordsCountAsFailedLoginsAndLockTheAddressOut()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        for (var i = 0; i < 3; i++)
        {
            using var failure = await ChangeAsync(host, "alice", "wrong-password");

            Assert.AreEqual(HttpStatusCode.Unauthorized, failure.StatusCode);
        }

        // Locked out now, with the right old password too, and out of /login as well.
        using var locked = await ChangeAsync(host, "alice", WebAPIHost.Password);
        using var lockedLogin = await host.LoginAsync("alice");

        Assert.AreEqual((HttpStatusCode)429, locked.StatusCode);
        Assert.AreEqual(TimeSpan.FromMinutes(1), locked.Headers.RetryAfter?.Delta);
        Assert.AreEqual((HttpStatusCode)429, lockedLogin.StatusCode);

        // And it ends as /login's does.
        host.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));

        using var after = await ChangeAsync(host, "alice", WebAPIHost.Password);

        Assert.AreEqual(HttpStatusCode.NoContent, after.StatusCode);
    }

    [TestMethod]
    public async Task FailedLoginsLockPasswordChangeOutToo()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        for (var i = 0; i < 3; i++)
            (await host.LoginAsync("alice", "wrong-password")).Dispose();

        using var locked = await ChangeAsync(host, "alice", WebAPIHost.Password);

        Assert.AreEqual((HttpStatusCode)429, locked.StatusCode);
        Assert.IsNotNull(locked.Headers.RetryAfter?.Delta);

        // Nothing changed meanwhile.
        host.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));

        await AssertSignedInAsync(host, "alice", WebAPIHost.Password);
    }

    [TestMethod]
    public async Task UnknownNamesAndCaseAndTrailingSpacesShareTheLockout()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        (await ChangeAsync(host, "ALICE", "wrong-password")).Dispose();
        (await ChangeAsync(host, "alice ", "wrong-password")).Dispose();
        (await ChangeAsync(host, "Alice", "wrong-password")).Dispose();

        using var locked = await ChangeAsync(host, "alice", WebAPIHost.Password);

        Assert.AreEqual((HttpStatusCode)429, locked.StatusCode);

        for (var i = 0; i < 3; i++)
            (await ChangeAsync(host, "nobody", "wrong-password")).Dispose();

        using var unknownLocked = await ChangeAsync(host, "nobody", "wrong-password");

        Assert.AreEqual((HttpStatusCode)429, unknownLocked.StatusCode, "a missing account locks out like a real one");
    }

    [TestMethod]
    public async Task AnAttackersLockoutDoesNotLockOutTheOwnerElsewhere()
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        for (var i = 0; i < 3; i++)
            (await ChangeAsync(host, "alice", "wrong-password", address: "203.0.113.7")).Dispose();

        using var owner = await ChangeAsync(host, "alice", WebAPIHost.Password, address: "198.51.100.1");

        Assert.AreEqual(HttpStatusCode.NoContent, owner.StatusCode);
    }

    [TestMethod]
    public async Task PasswordChangeIsRateLimitedPerAddressTogetherWithLogin()
    {
        // One allowance for both: each checks a password, so /password must not be a second set of tries.
        using var host = new WebAPIHost(new() { ["WebAPI:RateLimits:LoginPerMinute"] = "2" });
        await host.StartAsync();

        using (var change = await ChangeAsync(host, "alice", "wrong-password"))
            Assert.AreEqual(HttpStatusCode.Unauthorized, change.StatusCode);

        using (var login = await host.LoginAsync("alice", "wrong-password"))
            Assert.AreEqual(HttpStatusCode.Unauthorized, login.StatusCode);

        using var limited = await ChangeAsync(host, "alice", "wrong-password");
        using var limitedLogin = await host.LoginAsync("alice", "wrong-password");
        using var otherAddress = await ChangeAsync(host, "alice", "wrong-password", address: "198.51.100.99");

        Assert.AreEqual((HttpStatusCode)429, limited.StatusCode);
        Assert.IsNotNull(limited.Headers.RetryAfter?.Delta);
        Assert.AreEqual((HttpStatusCode)429, limitedLogin.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, otherAddress.StatusCode);
    }

    [TestMethod]
    public async Task ANewPasswordThatStartsLikeTheOldForSeventyTwoCharactersIsRefused()
    {
        // Only the first 72 characters of a password count, so this "change" would leave the old password working.
        using var host = new WebAPIHost();
        await host.StartAsync();

        var first = new string('a', 72) + "-first";
        var second = new string('a', 72) + "-second";

        using (var toLong = await ChangeAsync(host, "alice", WebAPIHost.Password, first))
            Assert.AreEqual(HttpStatusCode.NoContent, toLong.StatusCode);

        using (var same = await ChangeAsync(host, "alice", first, second))
            Assert.AreEqual(HttpStatusCode.BadRequest, same.StatusCode);

        // Refused before any lookup, so it says nothing about the account: an unknown name is answered the same.
        using (var unknown = await ChangeAsync(host, "nobody", first, second))
            Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);

        using (var different = await ChangeAsync(host, "alice", first, new string('b', 72) + "-second"))
            Assert.AreEqual(HttpStatusCode.NoContent, different.StatusCode);
    }

    [TestMethod]
    public async Task ASignInFromBeforeAPasswordChangeNoLongerStands()
    {
        // What the Login server asks before it acts again for a game client that signed in earlier (AccountSignIn).
        using var host = new WebAPIHost();
        await host.StartAsync();

        ulong userId;
        string passwordAtSignIn;

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.AsNoTracking().SingleAsync(x => x.Username == "alice");

            userId = alice.Id;
            passwordAtSignIn = alice.Password;

            Assert.IsTrue(Sanctuary.Database.AccountSignIn.StillStands(dbContext, userId, passwordAtSignIn));
            Assert.IsFalse(Sanctuary.Database.AccountSignIn.StillStands(dbContext, userId, null));
            Assert.IsFalse(Sanctuary.Database.AccountSignIn.StillStands(dbContext, 0, passwordAtSignIn));
            Assert.IsFalse(Sanctuary.Database.AccountSignIn.StillStands(dbContext, userId, passwordAtSignIn.ToUpperInvariant()), "compared exactly");
        }

        using (var change = await ChangeAsync(host, "alice", WebAPIHost.Password))
            Assert.AreEqual(HttpStatusCode.NoContent, change.StatusCode);

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            Assert.IsFalse(Sanctuary.Database.AccountSignIn.StillStands(dbContext, userId, passwordAtSignIn));

            var now = (await dbContext.Users.AsNoTracking().SingleAsync(x => x.Id == userId)).Password;

            Assert.IsTrue(Sanctuary.Database.AccountSignIn.StillStands(dbContext, userId, now), "a sign-in made after the change stands");
        }
    }

    [TestMethod]
    public async Task ABannedAccountIsRefusedAsLoginRefusesItAndItsTokensAreRevoked()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        // The seeded ban is on the account "banned"; tokens it holds from before are revoked by the refusal.
        var before = await PasswordHashOfAsync(host, "banned");

        await AddLiveTokenAsync(host, "banned");

        using var response = await ChangeAsync(host, "banned", WebAPIHost.Password);
        using var login = await host.LoginAsync("banned");

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.AreEqual(login.StatusCode, response.StatusCode);
        Assert.AreEqual(before, await PasswordHashOfAsync(host, "banned"), "a banned account's password is left alone");

        Assert.AreEqual(0, await LiveTokensAsync(host, "banned"));
    }

    [TestMethod]
    public async Task AWrongOldPasswordOnABannedAccountIsStillJustWrong()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var response = await ChangeAsync(host, "banned", "wrong-password");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, "a ban is not revealed to someone who doesn't know the password");
    }

    // ---- the new password: registration's rules ----

    [TestMethod]
    [DataRow("short")]
    [DataRow("")]
    [DataRow("caf\u00e9-password")]
    [DataRow("\uff50\uff41\uff53\uff53\uff57\uff4f\uff52\uff44")]
    public async Task ANewPasswordRegistrationWouldRefuseIsRefusedWithItsMessages(string newPassword)
    {
        using var host = new WebAPIHost(Lockout(perAddress: 3));
        await host.StartAsync();

        var before = await PasswordHashOfAsync(host, "alice");

        using var response = await ChangeAsync(host, "alice", WebAPIHost.Password, newPassword);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(before, await PasswordHashOfAsync(host, "alice"));

        var problem = await response.Content.ReadAsStringAsync();

        Assert.IsTrue(
            problem.Contains("Password must be between 6 and 100 characters long.", StringComparison.Ordinal)
            || problem.Contains("Password can only contain ASCII characters.", StringComparison.Ordinal)
            || problem.Contains("New password is required.", StringComparison.Ordinal),
            problem);

        // A bad new password says nothing about the old one, so it isn't a failed login.
        for (var i = 0; i < 5; i++)
            (await ChangeAsync(host, "alice", WebAPIHost.Password, newPassword)).Dispose();

        await AssertSignedInAsync(host, "alice", WebAPIHost.Password);
    }

    [TestMethod]
    public async Task ALongestAllowedNewPasswordWorksAndOneCharacterMoreDoesNot()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var tooLong = await ChangeAsync(host, "alice", WebAPIHost.Password, new string('a', 101));

        Assert.AreEqual(HttpStatusCode.BadRequest, tooLong.StatusCode);

        var longest = new string('a', 100);

        using var ok = await ChangeAsync(host, "alice", WebAPIHost.Password, longest);

        Assert.AreEqual(HttpStatusCode.NoContent, ok.StatusCode);

        await AssertSignedInAsync(host, "alice", longest);
    }

    [TestMethod]
    public async Task TheNewPasswordMustDifferFromTheOldOne()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var response = await ChangeAsync(host, "alice", WebAPIHost.Password, WebAPIHost.Password);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("must be different", await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task MissingAndOverlongFieldsAreRefusedBeforeAnyLookup()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var client = host.CreateClient(WebAPIHost.DefaultAddress);

        using var noOld = await client.PostAsJsonAsync("/password", new { username = "alice", newPassword = NewPassword });
        using var noNew = await client.PostAsJsonAsync("/password", new { username = "alice", oldPassword = WebAPIHost.Password });
        using var noName = await client.PostAsJsonAsync("/password", new { oldPassword = WebAPIHost.Password, newPassword = NewPassword });
        using var longOld = await ChangeAsync(host, "alice", new string('a', 101));
        using var longName = await ChangeAsync(host, new string('a', 51), WebAPIHost.Password);

        Assert.AreEqual(HttpStatusCode.BadRequest, noOld.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, noNew.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, noName.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, longOld.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, longName.StatusCode);
    }

    [TestMethod]
    public async Task ABodyOverFourKilobytesIsRefused()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        using var response = await ChangeAsync(host, "alice", WebAPIHost.Password, new string('a', 5000));

        Assert.IsTrue(response.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest, response.StatusCode.ToString());

        await AssertSignedInAsync(host, "alice", WebAPIHost.Password);
    }

    // ---- races ----

    [TestMethod]
    public async Task TwoChangesWithTheSameOldPasswordAtOnceDoNotBothWin()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        var first = ChangeAsync(host, "alice", WebAPIHost.Password, "first-new-pass");
        var second = ChangeAsync(host, "alice", WebAPIHost.Password, "second-new-pass", address: "198.51.100.2");

        var responses = await Task.WhenAll(first, second);

        try
        {
            var statuses = responses.Select(x => x.StatusCode).Order().ToArray();

            CollectionAssert.AreEqual(new[] { HttpStatusCode.NoContent, HttpStatusCode.Unauthorized }, statuses);

            // Only the winner's password works.
            var winner = responses[0].StatusCode == HttpStatusCode.NoContent ? "first-new-pass" : "second-new-pass";
            var loser = winner == "first-new-pass" ? "second-new-pass" : "first-new-pass";

            await AssertSignedInAsync(host, "alice", winner);
            await AssertNotSignedInAsync(host, "alice", loser);
        }
        finally
        {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    // ---- the commit fails, and the database setup tries again ----

    [TestMethod]
    public async Task AChangeThatWasSavedButNeverConfirmedStillCounts()
    {
        using var host = new WebAPIHost();

        if (host.IsOnMariaDb)
            Assert.Inconclusive("Fails a commit on purpose, which only the Sqlite host can.");

        await host.StartAsync();
        await host.LoginWithDeviceAsync("alice");

        host.FailingCommit.LoseTheNextAnswer();

        // Made again from the start, the change would find the old password already gone and answer 401.
        using var response = await ChangeAsync(host, "alice", WebAPIHost.Password);

        Assert.AreEqual(1, host.FailingCommit.Failures);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.AreEqual(0, await LiveTokensAsync(host, "alice"));

        await AssertSignedInAsync(host, "alice", NewPassword);
        await AssertNotSignedInAsync(host, "alice", WebAPIHost.Password);
    }

    [TestMethod]
    public async Task AChangeThatWasNotSavedIsMadeAgain()
    {
        using var host = new WebAPIHost();

        if (host.IsOnMariaDb)
            Assert.Inconclusive("Fails a commit on purpose, which only the Sqlite host can.");

        await host.StartAsync();
        await host.LoginWithDeviceAsync("alice");

        host.FailingCommit.FailTheNext();

        using var response = await ChangeAsync(host, "alice", WebAPIHost.Password);

        Assert.AreEqual(1, host.FailingCommit.Failures);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.AreEqual(0, await LiveTokensAsync(host, "alice"));

        await AssertSignedInAsync(host, "alice", NewPassword);
        await AssertNotSignedInAsync(host, "alice", WebAPIHost.Password);
    }

    // ---- logs ----

    [TestMethod]
    public async Task NoLogLineContainsEitherPassword()
    {
        using var host = new WebAPIHost(captureLogs: true);
        await host.StartAsync();

        const string oldSecret = "old-secret-Zq81";
        const string newSecret = "new-secret-Xv47";
        const string wrongSecret = "wrong-secret-Tm22";

        // Make an account whose password is distinctive, then every path: wrong, too short, unknown name, banned,
        // success.
        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.SingleAsync(x => x.Username == "alice");

            alice.Password = BC.HashPassword(oldSecret, BC.GenerateSalt(4));

            await dbContext.SaveChangesAsync();
        }

        (await ChangeAsync(host, "alice", wrongSecret, newSecret)).Dispose();
        (await ChangeAsync(host, "nobody", wrongSecret, newSecret)).Dispose();
        (await ChangeAsync(host, "alice", oldSecret, "short")).Dispose();
        (await ChangeAsync(host, "alice", oldSecret, oldSecret)).Dispose();
        (await ChangeAsync(host, "banned", WebAPIHost.Password, newSecret)).Dispose();
        (await ChangeAsync(host, "alice", oldSecret, newSecret)).Dispose();

        await AssertSignedInAsync(host, "alice", newSecret);

        var entries = host.Logs!.Entries;

        Assert.IsGreaterThan(0, entries.Length);

        await using var verify = await host.CreateDbContextAsync();
        var newHash = (await verify.Users.AsNoTracking().SingleAsync(x => x.Username == "alice")).Password;

        foreach (var secret in new[] { oldSecret, newSecret, wrongSecret, WebAPIHost.Password, newHash })
            Assert.IsFalse(entries.Any(x => x.Contains(secret, StringComparison.Ordinal)), $"a log line holds {(secret == newHash ? "the new hash" : "a password")}");

        Assert.IsTrue(entries.Any(x => x.Contains("Password changed", StringComparison.Ordinal)), "the change itself is logged, by user id");
    }

    // ---- staff reset ----

    [TestMethod]
    public async Task AHashMadeByHtpasswdAsTheStaffResetNotesTellStaffToMakeItSignsIn()
    {
        // docs/webapi.md ("Staff password reset") has staff make the hash with `htpasswd -nBC 11`, which writes
        // bcrypt's $2y$ form; this is the same hash with that prefix.
        using var host = new WebAPIHost();
        await host.StartAsync();

        var hash = BC.HashPassword("temporary-pass", BC.GenerateSalt(4));

        Assert.StartsWith("$2a$", hash);

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.SingleAsync(x => x.Username == "alice");

            alice.Password = "$2y$" + hash[4..];

            await dbContext.SaveChangesAsync();
        }

        await AssertSignedInAsync(host, "alice", "temporary-pass");

        // And the player can then change it, which stores it the way registration does.
        using var response = await ChangeAsync(host, "alice", "temporary-pass");

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);

        await AssertSignedInAsync(host, "alice", NewPassword);
    }
}
