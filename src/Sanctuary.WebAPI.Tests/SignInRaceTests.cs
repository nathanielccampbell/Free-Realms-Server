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
            await SendAsync(HttpStatusCode.OK, Enumerable.Range(0, 8).Select(_ => LoginAsync(host)));

            var live = await CurrentTokensAsync(host);

            Assert.IsLessThanOrEqualTo(5, live.Count, $"round {round}: more PCs are signed in than an account may have");
            Assert.IsNotEmpty(live, $"round {round}: everyone was signed out");
        }
    }

    [TestMethod]
    public async Task ManyUsesOfOneTokenAtTheSameMomentNeverLeaveTwoThatWork()
    {
        using var host = new WebAPIHost();
        await host.StartAsync();

        for (var round = 0; round < 10; round++)
        {
            var login = await host.LoginWithDeviceAsync("alice");

            // Two uses at once are an exchange and its one allowed retry. From the third on it is a stolen token, and
            // the whole sign-in ends.
            await SendAsync(null, Enumerable.Range(0, 5).Select(_ => host.SessionAsync(login.DeviceToken)));

            Assert.IsEmpty(await CurrentTokensAsync(host), $"round {round}: a token used five times still has one that works");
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
            var players = new List<Task<int>>();

            for (var pc = 0; pc < 3; pc++)
                players.Add(PlayUntilSignedOutAsync(host, await TokenAsync(host, passwords[round])));

            using var change = await host.CreateClient(WebAPIHost.DefaultAddress).PostAsJsonAsync("/password",
                new { username = "alice", oldPassword = passwords[round], newPassword = passwords[round + 1] });

            Assert.AreEqual(HttpStatusCode.NoContent, change.StatusCode, $"round {round}");

            foreach (var exchanges in await Task.WhenAll(players))
                Assert.IsGreaterThan(0, exchanges, $"round {round}: a PC never got to play");

            Assert.IsEmpty(await CurrentTokensAsync(host), $"round {round}: a sign-in outlived the password change");
        }
    }

    private static async Task<int> PlayUntilSignedOutAsync(WebAPIHost host, string token)
    {
        // Far more than fit into one password change; the change ends the loop long before.
        for (var exchanges = 0; exchanges < 5_000; exchanges++)
        {
            using var response = await host.SessionAsync(token);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return exchanges;

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"after {exchanges} exchanges");

            token = (await response.Content.ReadFromJsonAsync<DeviceLoginBody>())!.DeviceToken!;
        }

        Assert.Fail("The password change never signed this PC out.");

        return 0;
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

    /// <summary>Waits for all of them. Each must get <paramref name="expected"/>, or anything but a server error when it's null.</summary>
    private static async Task SendAsync(HttpStatusCode? expected, IEnumerable<Task<HttpResponseMessage>> requests)
    {
        foreach (var response in await Task.WhenAll(requests))
        {
            using (response)
            {
                if (expected is not null)
                    Assert.AreEqual(expected, response.StatusCode);
                else
                    Assert.IsLessThan(500, (int)response.StatusCode, response.StatusCode.ToString());
            }
        }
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
