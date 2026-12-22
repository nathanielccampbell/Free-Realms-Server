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

    private static async Task<string> TokenAsync(WebAPIHost host, string password)
    {
        using var response = await LoginAsync(host, password);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        return (await response.Content.ReadFromJsonAsync<DeviceLoginBody>())!.DeviceToken!;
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
