using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Database.Entities;

namespace Sanctuary.WebAPI.Tests;

/// <summary>
/// Requests for one account at the same moment. Each writes the account's row and its device tokens, so on MariaDB
/// they wait for each other and can deadlock; Sqlite takes one writer at a time and shows none of that. The answers
/// and what is left in the table must be right on both, and no request may fail with a 500.
/// </summary>
[TestClass]
public class SignInRaceTests
{
    [TestMethod]
    public async Task SignInsAtTheSameMomentAllSucceedAndKeepToTheLimitOfPcs()
    {
        using var host = new WebAPIHost(new() { ["WebAPI:DeviceTokens:MaxPerAccount"] = "5" });
        await host.StartAsync();

        for (var round = 0; round < 5; round++)
        {
            var answers = await SendAsync(Enumerable.Range(0, 8).Select(_ => LoginAsync(host)));

            Assert.IsTrue(answers.All(x => x == HttpStatusCode.OK), $"round {round}: {string.Join(", ", answers)}");

            // Each sign-in counts the PCs after its own is saved, so the last one sees them all.
            Assert.HasCount(5, await CurrentTokensAsync(host), $"round {round}");
        }
    }

    [TestMethod]
    public async Task ThreeUsesOfOneTokenAtTheSameMomentEndTheSignIn()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        for (var round = 0; round < 20; round++)
        {
            var login = await host.LoginWithDeviceAsync("alice");

            // Two of them are an exchange and its one allowed retry. The third means that someone else has the token
            // too, so whichever that was, nobody is left with one that works.
            var answers = await SendAsync(Enumerable.Range(0, 3).Select(_ => host.SessionAsync(login.DeviceToken)));

            CollectionAssert.AreEquivalent(new[] { HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Unauthorized }, answers, $"round {round}: {string.Join(", ", answers)}");
            Assert.IsEmpty(await CurrentTokensAsync(host), $"round {round}: a token used three times still has one that works");
        }
    }

    [TestMethod]
    public async Task PlayingWhileThePasswordIsChangedEndsTheSignIn()
    {
        // The PCs here play hundreds of times a second, so neither limit on that may be what stops them.
        using var host = new WebAPIHost(new()
        {
            ["WebAPI:RateLimits:SessionPerMinute"] = "1000000",
            ["WebAPI:DeviceTokens:MaxFamilyTokens"] = "1000000",
        });
        await host.StartAsync();

        var passwords = new[] { WebAPIHost.Password, "second-password", "third-password", "fourth-password" };

        for (var round = 0; round + 1 < passwords.Length; round++)
        {
            // Three PCs, each trading its token over and over until it's refused.
            var players = new List<Task>();
            var playing = new List<Task>();

            for (var pc = 0; pc < 3; pc++)
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                // A client each, made here: the test host keeps them in a list that only one thread may add to.
                players.Add(PlayUntilSignedOutAsync(host.CreateClient(WebAPIHost.DefaultAddress), await TokenAsync(host, passwords[round]), started));
                playing.Add(started.Task);
            }

            await Task.WhenAll(playing);

            using var change = await host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/password",
                new { username = "alice", oldPassword = passwords[round], newPassword = passwords[round + 1] });

            Assert.AreEqual(HttpStatusCode.NoContent, change.StatusCode, $"round {round}");

            await Task.WhenAll(players);

            Assert.IsEmpty(await CurrentTokensAsync(host), $"round {round}: a sign-in outlived the password change");

            await using var dbContext = await host.CreateDbContextAsync();

            var alice = await dbContext.Users.AsNoTracking().SingleAsync(x => x.Username == "alice");

            Assert.IsNull(alice.Session, $"round {round}: a game session was made after the password change");
        }
    }

    [TestMethod]
    public async Task SigningInWithTheOldPasswordWhileItIsChangedLeavesNothingThatWorks()
    {
        // Many sign-ins from one account in a moment: the limit of PCs must not be what signs them out, and the ones
        // refused after the change must not lock the address out of the next round's change.
        using var host = new WebAPIHost(new()
        {
            ["WebAPI:RateLimits:LoginPerMinute"] = "1000000",
            ["WebAPI:DeviceTokens:MaxPerAccount"] = "1000",
            ["WebAPI:LoginLockout:FailuresPerAddress"] = "1000000",
            ["WebAPI:LoginLockout:FailuresPerAccount"] = "1000000",
        });
        await host.StartAsync();

        // The test accounts start with a hash that is quick to check. Once changed, it takes as long as on the live server,
        // and then most of a sign-in is between reading the account and storing the session: where a change has to land.
        await ChangePasswordAsync(host, WebAPIHost.Password, "password-0");

        for (var round = 0; round < 3; round++)
        {
            // Four PCs, each signing in with the old password over and over until it is refused, so that however long the
            // change takes, sign-ins are on their way when it is stored.
            var signIns = new List<Task<DeviceLoginBody>>();
            var signingIn = new List<Task>();

            for (var pc = 0; pc < 4; pc++)
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                signIns.Add(SignInUntilRefusedAsync(host.CreateClient(WebAPIHost.DefaultAddress), $"password-{round}", started));
                signingIn.Add(started.Task);
            }

            await Task.WhenAll(signingIn);
            await ChangePasswordAsync(host, $"password-{round}", $"password-{round + 1}");

            // Whatever a sign-in with the old password was given, none of it works once the password is changed.
            foreach (var last in await Task.WhenAll(signIns))
            {
                using var session = await host.SessionAsync(last.DeviceToken);

                Assert.AreEqual(HttpStatusCode.Unauthorized, session.StatusCode, $"round {round}: a token from the old password works after the change");
            }

            Assert.IsEmpty(await CurrentTokensAsync(host), $"round {round}: a sign-in outlived the password change");

            await using var dbContext = await host.CreateDbContextAsync();

            var alice = await dbContext.Users.AsNoTracking().SingleAsync(x => x.Username == "alice");

            Assert.IsNull(alice.Session, $"round {round}: a game session from the old password is left after the change");
        }
    }

    /// <summary>
    /// The race above with nothing left to chance: the change always lands at the worst moment for the sign-in, when it has
    /// checked the old password and stored nothing yet.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ASignInOvertakenByAPasswordChangeGetsNothingAndTakesNothing(bool signOutOthers)
    {
        using var host = new WebAPIHost();

        if (host.IsOnMariaDb)
            Assert.Inconclusive("Steps in between two queries, which only the Sqlite host can.");

        await host.StartAsync();

        // The owner changes the password and signs in with the new one.
        DeviceLoginBody? owner = null;

        host.Interruption.AfterTheAccountIsRead(async () =>
        {
            await ChangePasswordAsync(host, WebAPIHost.Password, "new-password");

            owner = await SignInAsync(host, "new-password");
        });

        using var overtaken = await host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/login",
            new { username = "alice", password = WebAPIHost.Password, device = "saved", signOutOthers });

        Assert.AreEqual(HttpStatusCode.Unauthorized, overtaken.StatusCode);
        Assert.IsNotNull(owner, "the password was changed during the sign-in");

        await using (var dbContext = await host.CreateDbContextAsync())
        {
            var alice = await dbContext.Users.AsNoTracking().SingleAsync(x => x.Username == "alice");

            Assert.IsTrue(alice.Session is null || alice.Session == owner.SessionId, "a game session from the old password is left");
        }

        // The owner's sign-in is the only one there is, and it still works.
        Assert.HasCount(1, await CurrentTokensAsync(host));

        await host.ExchangeAsync(owner.DeviceToken!);
    }

    /// <summary>
    /// Signs in over and over until the password is refused, which must not be the first time, and returns the last
    /// answer. <paramref name="started"/> is as for <see cref="PlayUntilSignedOutAsync"/>.
    /// </summary>
    private static async Task<DeviceLoginBody> SignInUntilRefusedAsync(HttpClient client, string password, TaskCompletionSource started)
    {
        DeviceLoginBody? last = null;

        try
        {
            // Far more than fit into one password change; the change ends the loop long before.
            for (var signIns = 0; signIns < 1_000; signIns++)
            {
                using var response = await client.PostAsJsonAsync("/login", new { username = "alice", password, device = "saved" });

                if (response.StatusCode == HttpStatusCode.Unauthorized && last is not null)
                    return last;

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"after {signIns} sign-ins");

                last = await response.Content.ReadFromJsonAsync<DeviceLoginBody>();

                started.TrySetResult();
            }

            throw new AssertFailedException("The password change never ended the sign-ins.");
        }
        finally
        {
            started.TrySetResult();
        }
    }

    /// <summary>
    /// Trades a token over and over until it's refused, which must not be the first time. <paramref name="started"/> ends
    /// after the first trade, and also when this fails, so that a failure is reported and not waited for.
    /// </summary>
    private static async Task PlayUntilSignedOutAsync(HttpClient client, string token, TaskCompletionSource started)
    {
        try
        {
            // Far more than fit into one password change; the change ends the loop long before.
            for (var exchanges = 0; exchanges < 5_000; exchanges++)
            {
                using var response = await client.PostAsJsonAsync("/session", new { deviceToken = token });

                if (response.StatusCode == HttpStatusCode.Unauthorized && exchanges > 0)
                    return;

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"after {exchanges} exchanges");

                token = (await response.Content.ReadFromJsonAsync<DeviceLoginBody>())!.DeviceToken!;

                started.TrySetResult();
            }

            Assert.Fail("The password change never signed this PC out.");
        }
        finally
        {
            started.TrySetResult();
        }
    }

    private static Task<HttpResponseMessage> LoginAsync(WebAPIHost host, string password = WebAPIHost.Password)
    {
        return host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/login", new { username = "alice", password, device = "saved" });
    }

    private static async Task<DeviceLoginBody> SignInAsync(WebAPIHost host, string password)
    {
        using var response = await LoginAsync(host, password);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        return (await response.Content.ReadFromJsonAsync<DeviceLoginBody>())!;
    }

    private static async Task<string> TokenAsync(WebAPIHost host, string password)
    {
        return (await SignInAsync(host, password)).DeviceToken!;
    }

    private static async Task ChangePasswordAsync(WebAPIHost host, string oldPassword, string newPassword)
    {
        using var response = await host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/password",
            new { username = "alice", oldPassword, newPassword });

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>The answers to requests that were all sent before the first was answered.</summary>
    private static async Task<List<HttpStatusCode>> SendAsync(IEnumerable<Task<HttpResponseMessage>> requests)
    {
        var answers = new List<HttpStatusCode>();

        foreach (var response in await Task.WhenAll(requests))
        {
            answers.Add(response.StatusCode);
            response.Dispose();
        }

        return answers;
    }

    /// <summary>
    /// The tokens that work, after checking what must hold however the requests met: a sign-in has at most one, and
    /// once any part of it is revoked, all of it is.
    /// </summary>
    private static async Task<List<DbDeviceToken>> CurrentTokensAsync(WebAPIHost host)
    {
        await using var dbContext = await host.CreateDbContextAsync();

        var tokens = await dbContext.DeviceTokens.AsNoTracking().ToListAsync();

        foreach (var family in tokens.GroupBy(x => x.FamilyId))
        {
            Assert.IsLessThanOrEqualTo(1, family.Count(x => x.ReplacedById is null && x.RevokedAt is null), "one sign-in has two tokens that work");
            Assert.IsTrue(family.All(x => x.RevokedAt is null) || family.All(x => x.RevokedAt is not null), "a sign-in is only partly revoked");
        }

        return tokens.Where(x => x.ReplacedById is null && x.RevokedAt is null).ToList();
    }
}
