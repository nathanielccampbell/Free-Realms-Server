using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Launcher.Handlers;
using Launcher.Helpers;
using Launcher.Models;

using NLog;
using NLog.Config;
using NLog.Targets;

namespace Launcher.Tests;

/// <summary>
/// "Signed in until you close the launcher" (project-notes/launcher-saved-login-tasks.md, task B): the device token the
/// launcher holds in memory, where it may go, and what happens to it. Every token here is made up.
/// </summary>
[TestClass]
public class AccountSessionTests
{
    private const string BaseUrl = "https://play.example.com";
    private const string FirstToken = "tok-first_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string SecondToken = "tok-second_BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private const string ThirdToken = "tok-third_CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Granted(string sessionId, string token, string? username = "Nate")
        => Json(HttpStatusCode.OK, $$"""{"sessionId":"{{sessionId}}","launchArguments":"Portrait:UploadUrl=https://play.example.com/image/x","deviceToken":"{{token}}","username":{{(username is null ? "null" : $"\"{username}\"")}}}""");

    private static (HttpClient Client, StubHandler Stub) Client(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var stub = new StubHandler(respond);
        return (new HttpClient(new TransportPolicyHandler(stub)), stub);
    }

    private static AccountSession SignedIn(string url = BaseUrl, string token = FirstToken, string? serverName = "Nate")
    {
        var account = new AccountSession();

        var signedIn = account.SignIn(url, "nate", new LoginResponse { SessionId = "s0", DeviceToken = token, Username = serverName }, out _);

        Assert.IsTrue(signedIn);

        return account;
    }

    // --- Signing in ---------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task Login_asks_for_a_memory_token_only_when_told_to()
    {
        var (client, stub) = Client(_ => Json(HttpStatusCode.OK, """{"sessionId":"abc","launchArguments":null}"""));

        await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");
        Assert.AreEqual("""{"username":"nate","password":"hunter22"}""", stub.LastBody, "A login that asks for nothing extra is the body older launchers sent.");

        await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22", device: WebApiClient.MemoryDevice);
        Assert.AreEqual("""{"username":"nate","password":"hunter22","device":"memory"}""", stub.LastBody);

        await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22", device: WebApiClient.MemoryDevice, signOutOthers: true);
        Assert.AreEqual("""{"username":"nate","password":"hunter22","device":"memory","signOutOthers":true}""", stub.LastBody);
    }

    [TestMethod]
    public async Task Login_answer_with_a_token_is_signed_in_and_names_the_account()
    {
        var (client, _) = Client(_ => Granted("s1", FirstToken, "Nate_Real"));

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22", device: WebApiClient.MemoryDevice);

        var account = new AccountSession();

        Assert.IsTrue(account.SignIn(BaseUrl, "nate", result.Login!, out _));
        Assert.IsTrue(account.IsSignedIn);
        Assert.AreEqual("Nate_Real", account.Username, "The name as the server stores it.");
    }

    [TestMethod]
    public async Task A_server_without_device_tokens_keeps_the_one_shot_behaviour()
    {
        // A stock server, or one with device tokens off, answers with no deviceToken.
        var (client, _) = Client(_ => Json(HttpStatusCode.OK, """{"sessionId":"abc","launchArguments":"X=1"}"""));

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22", device: WebApiClient.MemoryDevice);

        Assert.AreEqual(WebApiStatus.Ok, result.Status);
        Assert.AreEqual("abc", result.Login!.SessionId);

        var account = new AccountSession();

        Assert.IsFalse(account.SignIn(BaseUrl, "nate", result.Login, out var declined));
        Assert.IsNull(declined, "The server issued no token, so there is nothing to cancel.");
        Assert.IsFalse(account.IsSignedIn);
    }

    [TestMethod]
    [DataRow("has space")]
    [DataRow("plus+and/slash==")]
    [DataRow("dots.are.not.base64url")]
    [DataRow("")]
    public async Task A_token_that_isnt_base64url_is_ignored(string token)
    {
        var (client, _) = Client(_ => Granted("s1", token));

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22", device: WebApiClient.MemoryDevice);

        Assert.AreEqual(WebApiStatus.Ok, result.Status, "The sign-in itself is fine; the player just isn't kept signed in.");
        Assert.IsNull(result.Login!.DeviceToken);
        Assert.IsFalse(new AccountSession().SignIn(BaseUrl, "nate", result.Login, out _));
    }

    [TestMethod]
    public async Task A_token_longer_than_64_characters_is_ignored()
    {
        var (client, _) = Client(_ => Granted("s1", new string('A', 65)));
        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22", device: WebApiClient.MemoryDevice);
        Assert.IsNull(result.Login!.DeviceToken);

        (client, _) = Client(_ => Granted("s1", new string('A', 64)));
        result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22", device: WebApiClient.MemoryDevice);
        Assert.AreEqual(new string('A', 64), result.Login!.DeviceToken);
    }

    [TestMethod]
    [DataRow("<b>Admin</b>")]
    [DataRow("a name with spaces")]
    [DataRow("")]
    [DataRow("0123456789012345678901234567890123456789012345678901")]
    public void A_name_the_server_makes_up_is_not_shown(string hostileName)
    {
        var account = new AccountSession();

        account.SignIn(BaseUrl, "nate", new LoginResponse { SessionId = "s", DeviceToken = FirstToken, Username = hostileName }, out _);

        Assert.AreEqual("nate", account.Username, "What the player typed is used instead.");
    }

    [TestMethod]
    public async Task A_token_isnt_held_for_a_public_http_address_and_there_is_nobody_to_cancel_it_with()
    {
        var account = new AccountSession();

        Assert.IsFalse(account.SignIn("http://play.example.com", "nate", new LoginResponse { SessionId = "s", DeviceToken = FirstToken }, out var declined));
        Assert.IsFalse(account.IsSignedIn);

        // The address is one the launcher never talks to, so the token is just dropped.
        Assert.IsNotNull(declined);

        var (client, stub) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK));

        Assert.IsFalse(await declined.SendAsync(client));
        Assert.AreEqual(0, stub.Calls);
    }

    [TestMethod]
    public void A_token_that_is_not_well_formed_has_nothing_to_cancel()
    {
        var account = new AccountSession();

        Assert.IsFalse(account.SignIn(BaseUrl, "nate", new LoginResponse { SessionId = "s", DeviceToken = "has space" }, out var declined));
        Assert.IsNull(declined);
    }

    [TestMethod]
    [DataRow("http://127.0.0.1:5000")]
    [DataRow("http://localhost:5000/api")]
    [DataRow("http://192.168.1.20:5000")]
    public async Task A_local_http_test_server_may_hold_a_memory_token(string url)
    {
        var account = SignedIn(url);

        var (client, stub) = Client(_ => Granted("s2", SecondToken));

        var trade = await account.TradeAsync(client, url);

        Assert.AreEqual(SessionOutcome.Ready, trade.Outcome);
        Assert.AreEqual(1, stub.Calls);
    }

    // --- Play with a token --------------------------------------------------------------------------------------

    [TestMethod]
    public async Task Play_trades_the_token_for_a_session_and_keeps_the_new_token()
    {
        var account = SignedIn();
        var tokens = new Queue<string>([SecondToken, ThirdToken]);
        var (client, stub) = Client(_ => Granted($"session-{tokens.Count}", tokens.Dequeue()));

        var first = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.Ready, first.Outcome);
        Assert.AreEqual("https://play.example.com/session", stub.LastRequest!.RequestUri!.ToString());
        Assert.AreEqual($$"""{"deviceToken":"{{FirstToken}}"}""", stub.LastBody, "Only the token, in the body.");
        Assert.AreEqual("session-2", first.Session!.SessionId);
        StringAssert.Contains(first.Session.LaunchArguments, "Portrait:UploadUrl");

        var second = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.Ready, second.Outcome);
        Assert.AreEqual($$"""{"deviceToken":"{{SecondToken}}"}""", stub.LastBody, "The second Play sends the token the first one returned, not the old one.");
        Assert.IsTrue(account.IsSignedIn);
    }

    [TestMethod]
    public async Task The_token_is_never_in_the_url_or_a_header()
    {
        var account = SignedIn();
        var (client, stub) = Client(_ => Granted("s2", SecondToken));

        await account.TradeAsync(client, BaseUrl);

        var request = stub.LastRequest!;

        Assert.IsFalse(request.RequestUri!.ToString().Contains(FirstToken));
        Assert.AreEqual(string.Empty, request.RequestUri.Query);
        Assert.IsNull(request.Headers.Authorization);
        Assert.IsFalse(request.Headers.Any(h => h.Value.Any(v => v.Contains(FirstToken))));
    }

    [TestMethod]
    public async Task A_server_with_a_path_in_its_address_keeps_the_token()
    {
        var account = SignedIn("https://play.example.com/api");
        var (client, stub) = Client(_ => Granted("s2", SecondToken));

        var trade = await account.TradeAsync(client, "https://play.example.com/api/");

        Assert.AreEqual(SessionOutcome.Ready, trade.Outcome);
        Assert.AreEqual("https://play.example.com/api/session", stub.LastRequest!.RequestUri!.ToString());
    }

    [TestMethod]
    [DataRow("https://PLAY.Example.com/")]
    [DataRow("https://play.example.com:443")]
    [DataRow("https://play.example.com/other-path")]
    public async Task The_same_origin_written_another_way_is_still_the_issuer(string current)
    {
        var account = SignedIn();
        var (client, stub) = Client(_ => Granted("s2", SecondToken));

        var trade = await account.TradeAsync(client, current);

        Assert.AreEqual(SessionOutcome.Ready, trade.Outcome);
        Assert.AreEqual(1, stub.Calls);
    }

    [TestMethod]
    [DataRow("https://evil.example.net")]
    [DataRow("https://play.example.com:8443")]
    [DataRow("https://play.example.com.evil.net")]
    [DataRow("https://api.play.example.com")]
    [DataRow("https://play.example.com@evil.net")]
    [DataRow("http://play.example.com")]
    [DataRow("http://127.0.0.1:5000")]
    [DataRow("ftp://play.example.com")]
    [DataRow("not a url")]
    [DataRow("")]
    public async Task A_changed_sign_in_address_drops_the_token_and_sends_nothing(string current)
    {
        var account = SignedIn();
        var (client, stub) = Client(_ => Granted("s2", SecondToken));

        var trade = await account.TradeAsync(client, current);

        Assert.AreEqual(SessionOutcome.AddressChanged, trade.Outcome);
        Assert.IsFalse(account.IsSignedIn);
        Assert.IsNull(account.Username);

        // The token went back to the address that issued it, to be cancelled, and nowhere else.
        Assert.AreEqual(1, stub.Calls, "The token must not reach the new address; the issuer is told to cancel it.");
        Assert.AreEqual("https://play.example.com/logout", stub.Sent[0].Url);
        Assert.AreEqual($$"""{"deviceToken":"{{FirstToken}}"}""", stub.Sent[0].Body);

        // Gone for good: pointing the address back doesn't bring it back.
        var again = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.NotSignedIn, again.Outcome);
        Assert.AreEqual(1, stub.Calls);
    }

    [TestMethod]
    public void A_manifest_refresh_that_changes_the_address_signs_out_at_once()
    {
        var account = SignedIn();

        Assert.IsFalse(account.DropIfAddressChanged(BaseUrl, out var none));
        Assert.IsNull(none);
        Assert.IsTrue(account.IsSignedIn);

        Assert.IsTrue(account.DropIfAddressChanged("https://evil.example.net", out var signOut));
        Assert.IsFalse(account.IsSignedIn);
        Assert.IsNotNull(signOut, "The issuing address is told, once.");

        Assert.IsFalse(account.DropIfAddressChanged("https://evil.example.net", out var again), "Nothing left to drop.");
        Assert.IsNull(again);
    }

    [TestMethod]
    public async Task A_manifest_refresh_that_changes_the_address_cancels_the_token_at_the_issuer_not_the_new_address()
    {
        var account = SignedIn("https://play.example.com/api");
        var (client, stub) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK));

        Assert.IsTrue(account.DropIfAddressChanged("https://evil.example.net/api", out var signOut));
        Assert.IsTrue(await signOut!.SendAsync(client));

        Assert.AreEqual(1, stub.Calls);
        Assert.AreEqual("https://play.example.com/api/logout", stub.Sent[0].Url);
        Assert.AreEqual($$"""{"deviceToken":"{{FirstToken}}"}""", stub.Sent[0].Body);
    }

    [TestMethod]
    public async Task A_refresh_that_changes_the_address_during_a_trade_leaves_the_cancelling_to_the_trade()
    {
        var account = SignedIn();
        var release = new TaskCompletionSource();
        var paths = new List<string>();

        var client = new HttpClient(new TransportPolicyHandler(new DelayedHandler(async () =>
        {
            await release.Task;
            return Granted("s2", SecondToken);
        }, request => paths.Add(request.RequestUri!.Host + request.RequestUri.AbsolutePath))));

        var trade = account.TradeAsync(client, BaseUrl);

        Assert.IsTrue(account.DropIfAddressChanged("https://evil.example.net", out var signOut));
        Assert.IsNull(signOut, "The token is on the wire already; the one that comes back is cancelled instead.");

        release.SetResult();

        Assert.AreEqual(SessionOutcome.NotSignedIn, (await trade).Outcome);
        CollectionAssert.AreEqual(new[] { "play.example.com/session", "play.example.com/logout" }, paths);
    }

    [TestMethod]
    public async Task A_token_for_https_never_goes_over_plain_http_to_a_public_host()
    {
        var account = SignedIn();
        var (client, stub) = Client(_ => Granted("s2", SecondToken));

        var trade = await account.TradeAsync(client, "http://play.example.com");

        Assert.AreEqual(SessionOutcome.AddressChanged, trade.Outcome);
        Assert.AreEqual(1, stub.Calls);
        Assert.AreEqual("https://play.example.com/logout", stub.Sent[0].Url, "Cancelled at the issuer, over HTTPS.");
    }

    [TestMethod]
    public async Task The_transport_policy_also_stops_a_session_request_to_plain_http_on_the_internet()
    {
        // Even if a caller skipped the origin check, the HTTP client itself refuses.
        var (client, stub) = Client(_ => Granted("s2", SecondToken));

        var result = await WebApiClient.SessionAsync(client, "http://play.example.com", FirstToken);

        Assert.AreEqual(WebApiStatus.Insecure, result.Status);
        Assert.AreEqual(0, stub.Calls);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized)]
    [DataRow(HttpStatusCode.NotFound)]
    public async Task A_refused_token_is_dropped(HttpStatusCode status)
    {
        var account = SignedIn();
        var (client, stub) = Client(_ => new HttpResponseMessage(status));

        var trade = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.SignInEnded, trade.Outcome);
        Assert.IsFalse(account.IsSignedIn);
        Assert.AreEqual("Nate", account.LastUsername, "So the sign-in dialog can fill the name in.");
        Assert.AreEqual(1, stub.Calls, "Never retried.");
    }

    [TestMethod]
    public async Task A_banned_account_drops_the_token()
    {
        var account = SignedIn();
        var (client, _) = Client(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var trade = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.Banned, trade.Outcome);
        Assert.IsFalse(account.IsSignedIn);
    }

    [TestMethod]
    public async Task A_short_wait_keeps_the_token()
    {
        var account = SignedIn();
        var (client, stub) = Client(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return response;
        });

        var trade = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.TryLater, trade.Outcome);
        Assert.AreEqual(TimeSpan.FromSeconds(30), trade.RetryAfter);
        Assert.IsTrue(account.IsSignedIn);
        Assert.AreEqual(1, stub.Calls, "Not retried by the launcher.");
    }

    [TestMethod]
    public async Task A_wait_of_days_asks_for_the_password_instead()
    {
        var account = SignedIn();
        var (client, stub) = Client(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromDays(2));
            return response;
        });

        var trade = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.SignInEnded, trade.Outcome);
        Assert.IsFalse(account.IsSignedIn);

        // The token it lets go is cancelled at the address that issued it, not left valid for hours.
        Assert.AreEqual(2, stub.Sent.Count);
        StringAssert.EndsWith(stub.Sent[1].Url, "/logout");
        StringAssert.StartsWith(stub.Sent[1].Url, BaseUrl.TrimEnd('/'));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    public async Task A_server_that_is_down_keeps_the_token(HttpStatusCode status)
    {
        // The answer may have been lost; the server accepts the old token once more for a minute.
        var account = SignedIn();
        var (client, _) = Client(_ => new HttpResponseMessage(status));

        var trade = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.Failed, trade.Outcome);
        Assert.AreEqual(WebApiStatus.ServerDown, trade.Result!.Status);
        Assert.IsTrue(account.IsSignedIn);
    }

    [TestMethod]
    public async Task No_answer_keeps_the_token()
    {
        var account = SignedIn();
        var (client, _) = Client(_ => throw new HttpRequestException("Connection refused"));

        var trade = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.Failed, trade.Outcome);
        Assert.IsTrue(account.IsSignedIn);
    }

    [TestMethod]
    public async Task A_redirect_answer_is_not_followed_and_keeps_the_token()
    {
        var account = SignedIn();
        var (client, stub) = Client(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://evil.example.net/session");
            return response;
        });

        var trade = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.Failed, trade.Outcome);
        Assert.AreEqual(1, stub.Calls);
    }

    [TestMethod]
    public async Task The_launchers_token_client_does_not_follow_a_redirect_to_another_address()
    {
        // A real loopback server that answers /session with a 307 to a second one. A 307 resends the body, which would
        // carry the token to wherever the answer points.
        using var elsewhere = new TcpListener(IPAddress.Loopback, 0);
        elsewhere.Start();
        var elsewherePort = ((IPEndPoint)elsewhere.LocalEndpoint).Port;
        var reached = false;

        _ = Task.Run(async () =>
        {
            try
            {
                using var _ = await elsewhere.AcceptTcpClientAsync();
                reached = true;
            }
            catch (Exception)
            {
                // Stopped by the test.
            }
        });

        using var issuer = new TcpListener(IPAddress.Loopback, 0);
        issuer.Start();
        var issuerUrl = $"http://127.0.0.1:{((IPEndPoint)issuer.LocalEndpoint).Port}";

        _ = Task.Run(async () =>
        {
            try
            {
                using var connection = await issuer.AcceptTcpClientAsync();
                var stream = connection.GetStream();
                var buffer = new byte[4096];
                var read = 0;

                while (!Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n") && read < buffer.Length)
                    read += await stream.ReadAsync(buffer.AsMemory(read));

                var answer = $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{elsewherePort}/stolen\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
            }
            catch (Exception)
            {
                // Stopped by the test.
            }
        });

        var account = SignedIn(issuerUrl);

        using var client = new HttpClient(HttpHelper.CreateHandler(followRedirects: false)) { Timeout = TimeSpan.FromSeconds(10) };

        var trade = await account.TradeAsync(client, issuerUrl);

        await Task.Delay(300);
        elsewhere.Stop();
        issuer.Stop();

        Assert.AreEqual(SessionOutcome.Failed, trade.Outcome);
        Assert.IsFalse(reached, "The token was sent to the address the redirect pointed at.");
    }

    [TestMethod]
    public async Task A_new_token_that_is_not_usable_signs_out_after_this_launch()
    {
        var account = SignedIn();
        var (client, _) = Client(_ => Granted("s2", "not valid!"));

        var trade = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.Ready, trade.Outcome, "The session itself is good.");
        Assert.IsFalse(account.IsSignedIn);
    }

    [TestMethod]
    public async Task A_session_answer_with_no_session_is_unexpected_and_keeps_the_token()
    {
        var account = SignedIn();
        var (client, _) = Client(_ => Json(HttpStatusCode.OK, """{"sessionId":"","deviceToken":"x"}"""));

        var trade = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.Failed, trade.Outcome);
        Assert.IsTrue(account.IsSignedIn);
    }

    [TestMethod]
    public async Task Two_Plays_at_once_send_the_token_once()
    {
        var account = SignedIn();
        var release = new TaskCompletionSource();
        var calls = 0;

        var client = new HttpClient(new TransportPolicyHandler(new DelayedHandler(async () =>
        {
            Interlocked.Increment(ref calls);
            await release.Task;
            return Granted("s2", SecondToken);
        })));

        var first = account.TradeAsync(client, BaseUrl);
        var second = await account.TradeAsync(client, BaseUrl);

        Assert.AreEqual(SessionOutcome.Busy, second.Outcome);

        release.SetResult();

        Assert.AreEqual(SessionOutcome.Ready, (await first).Outcome);
        Assert.AreEqual(1, calls);
    }

    // --- Signing out ------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task Sign_out_forgets_the_token_and_tells_the_server()
    {
        var account = SignedIn();
        var (client, stub) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var pending = account.Detach();

        Assert.IsFalse(account.IsSignedIn, "Forgotten before the server is reached.");
        Assert.IsNotNull(pending);

        Assert.IsTrue(await pending.SendAsync(client));
        Assert.AreEqual("https://play.example.com/logout", stub.LastRequest!.RequestUri!.ToString());
        Assert.AreEqual($$"""{"deviceToken":"{{FirstToken}}"}""", stub.LastBody);
    }

    [TestMethod]
    public async Task Sign_out_with_no_answer_still_forgets_the_token()
    {
        var account = SignedIn();
        var (client, _) = Client(_ => throw new HttpRequestException("Connection refused"));

        var pending = account.Detach();

        Assert.IsFalse(await pending!.SendAsync(client));
        Assert.IsFalse(account.IsSignedIn);
    }

    [TestMethod]
    public async Task Sign_out_after_the_address_changed_still_goes_to_the_issuer_only()
    {
        // Detach takes no address: the token goes to the one that issued it, whatever the manifest says now.
        var account = SignedIn();
        var (client, stub) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var pending = account.Detach();

        Assert.IsFalse(account.IsSignedIn);
        Assert.IsTrue(await pending!.SendAsync(client));
        Assert.AreEqual("https://play.example.com/logout", stub.Sent.Single().Url);
    }

    [TestMethod]
    public async Task A_sign_out_does_not_follow_a_redirect_with_the_token()
    {
        var account = SignedIn();
        var (client, stub) = Client(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://evil.example.net/logout");
            return response;
        });

        // The stub doesn't follow redirects (like the launcher's token client): the answer is a failure, nothing more.
        Assert.IsFalse(await account.Detach()!.SendAsync(client));
        Assert.AreEqual(1, stub.Calls);
    }

    [TestMethod]
    public void Sign_out_when_not_signed_in_has_nothing_to_send()
    {
        Assert.IsNull(new AccountSession().Detach());
    }

    [TestMethod]
    public async Task Signing_out_while_Play_is_on_the_wire_cancels_the_token_that_comes_back()
    {
        var account = SignedIn();
        var release = new TaskCompletionSource();
        var bodies = new List<string>();

        var client = new HttpClient(new TransportPolicyHandler(new DelayedHandler(async () =>
        {
            await release.Task;
            return Granted("s2", SecondToken);
        }, request => bodies.Add(request.RequestUri!.AbsolutePath))));

        var trade = account.TradeAsync(client, BaseUrl);

        // The old token is on the wire already: it isn't sent a second time. The answer's token is cancelled instead.
        Assert.IsNull(account.Detach());
        Assert.IsFalse(account.IsSignedIn);

        release.SetResult();

        Assert.AreEqual(SessionOutcome.NotSignedIn, (await trade).Outcome, "The game isn't started after a sign-out.");
        CollectionAssert.AreEqual(new[] { "/session", "/logout" }, bodies);
        Assert.IsFalse(account.IsSignedIn);
    }

    [TestMethod]
    public async Task Logout_sends_the_token_in_the_body_to_logout()
    {
        var (client, stub) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await WebApiClient.LogoutAsync(client, BaseUrl, FirstToken);

        Assert.AreEqual(WebApiStatus.Ok, result.Status);
        Assert.AreEqual(HttpMethod.Post, stub.LastRequest!.Method);
        Assert.AreEqual("https://play.example.com/logout", stub.LastRequest.RequestUri!.ToString());
        Assert.AreEqual($$"""{"deviceToken":"{{FirstToken}}"}""", stub.LastBody, "Not signing out everywhere: that's for a later task.");
    }

    [TestMethod]
    public async Task Closing_while_Play_is_on_the_wire_waits_for_it_and_cancels_the_token_it_brings_back()
    {
        var account = SignedIn();
        var release = new TaskCompletionSource();
        var sent = new List<string>();

        var client = new HttpClient(new TransportPolicyHandler(new DelayedHandler(async () =>
        {
            await release.Task;
            return Granted("s2", SecondToken);
        }, request => sent.Add(request.RequestUri!.AbsolutePath + " " + request.Content!.ReadAsStringAsync().Result))));

        Assert.IsTrue(account.WhenIdle.IsCompleted, "Nothing on the wire yet.");

        var trade = account.TradeAsync(client, BaseUrl);
        var idle = account.WhenIdle;

        Assert.IsFalse(idle.IsCompleted);

        // What closing the launcher does: forget the account, and wait for the trade.
        Assert.IsNull(account.Detach());

        release.SetResult();
        await idle.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsTrue((await trade).Outcome == SessionOutcome.NotSignedIn);
        Assert.AreEqual(2, sent.Count);
        Assert.IsTrue(sent[0].StartsWith("/session "));
        Assert.AreEqual($$"""/logout {"deviceToken":"{{SecondToken}}"}""", sent[1], "The token the trade brought back is signed out.");
        Assert.IsTrue(account.WhenIdle.IsCompleted);
    }

    [TestMethod]
    public async Task Signing_out_while_Play_is_on_the_wire_and_failing_cancels_the_token_that_was_sent()
    {
        var account = SignedIn();
        var release = new TaskCompletionSource();
        var sent = new List<string>();

        var client = new HttpClient(new TransportPolicyHandler(new DelayedHandler(async () =>
        {
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }, request => sent.Add(request.RequestUri!.AbsolutePath + " " + request.Content!.ReadAsStringAsync().Result))));

        var trade = account.TradeAsync(client, BaseUrl);

        Assert.IsNull(account.Detach());

        release.SetResult();

        Assert.AreEqual(SessionOutcome.Failed, (await trade).Outcome);
        Assert.AreEqual($$"""/logout {"deviceToken":"{{FirstToken}}"}""", sent.Last(), "The old token still works on the server, so it is cancelled.");
    }

    // --- Sign in, then bind the token ---------------------------------------------------------------------------

    [TestMethod]
    public async Task A_sign_in_binds_the_token_to_the_address_it_was_sent_to()
    {
        var current = BaseUrl;
        var stub = new StubHandler(_ => Granted("s1", FirstToken, "Nate_Real"));
        var client = new HttpClient(new TransportPolicyHandler(stub));
        var account = new AccountSession();

        var attempt = await SignInFlow.LoginAndBindAsync(client, client, account, BaseUrl, () => current, "nate", "hunter22", signOutOthers: false);

        Assert.AreEqual(SignInOutcome.SignedIn, attempt.Outcome);
        Assert.AreEqual("s1", attempt.Login!.SessionId);
        Assert.IsTrue(account.IsSignedIn);
        Assert.AreEqual("Nate_Real", account.Username);
        Assert.AreEqual(1, stub.Calls);
        Assert.AreEqual("https://play.example.com/login", stub.Sent[0].Url);
    }

    [TestMethod]
    public async Task A_sign_in_is_kept_when_the_address_is_written_another_way()
    {
        var stub = new StubHandler(_ => Granted("s1", FirstToken));
        var client = new HttpClient(new TransportPolicyHandler(stub));
        var account = new AccountSession();

        var attempt = await SignInFlow.LoginAndBindAsync(client, client, account, BaseUrl, () => "https://PLAY.example.com:443/other", "nate", "hunter22", signOutOthers: false);

        Assert.AreEqual(SignInOutcome.SignedIn, attempt.Outcome);
        Assert.IsTrue(account.IsSignedIn);
    }

    [TestMethod]
    public async Task A_refresh_that_changes_the_address_during_sign_in_does_not_bind_the_token_to_the_new_address()
    {
        // The manifest is refreshed while the login request is on its way.
        var current = BaseUrl;

        var stub = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath != "/login")
                return new HttpResponseMessage(HttpStatusCode.OK);

            current = "https://evil.example.net";

            return Granted("s1", FirstToken);
        });

        var client = new HttpClient(new TransportPolicyHandler(stub));
        var account = new AccountSession();

        var attempt = await SignInFlow.LoginAndBindAsync(client, client, account, BaseUrl, () => current, "nate", "hunter22", signOutOthers: false);

        Assert.AreEqual(SignInOutcome.AddressChanged, attempt.Outcome);
        Assert.IsNull(attempt.Login, "The game is not started with a session from an address that is no longer the server's.");
        Assert.IsFalse(account.IsSignedIn, "Not held, and not bound to the new address.");

        // The password went to the address it was typed for; the token is cancelled there, and nothing reaches the new address.
        Assert.AreEqual(2, stub.Calls);
        Assert.AreEqual("https://play.example.com/login", stub.Sent[0].Url);
        Assert.AreEqual("https://play.example.com/logout", stub.Sent[1].Url);
        Assert.AreEqual($$"""{"deviceToken":"{{FirstToken}}"}""", stub.Sent[1].Body);
        Assert.IsFalse(stub.Sent.Any(s => s.Url.Contains("evil")));

        var trade = await account.TradeAsync(client, "https://evil.example.net");

        Assert.AreEqual(SessionOutcome.NotSignedIn, trade.Outcome);
        Assert.AreEqual(2, stub.Calls);
    }

    [TestMethod]
    public async Task A_change_of_address_during_sign_in_with_no_token_sends_nothing_more()
    {
        var current = BaseUrl;

        var stub = new StubHandler(_ =>
        {
            current = "https://evil.example.net";

            return Json(HttpStatusCode.OK, """{"sessionId":"s1","launchArguments":null}""");
        });

        var client = new HttpClient(new TransportPolicyHandler(stub));

        var attempt = await SignInFlow.LoginAndBindAsync(client, client, new AccountSession(), BaseUrl, () => current, "nate", "hunter22", signOutOthers: false);

        Assert.AreEqual(SignInOutcome.AddressChanged, attempt.Outcome);
        Assert.AreEqual(1, stub.Calls);
    }

    [TestMethod]
    public async Task A_failed_sign_in_holds_and_sends_nothing_more()
    {
        var stub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var client = new HttpClient(new TransportPolicyHandler(stub));
        var account = new AccountSession();

        var attempt = await SignInFlow.LoginAndBindAsync(client, client, account, BaseUrl, () => BaseUrl, "nate", "wrong", signOutOthers: false);

        Assert.AreEqual(SignInOutcome.Failed, attempt.Outcome);
        Assert.AreEqual(WebApiStatus.WrongCredentials, attempt.Result.Status);
        Assert.IsFalse(account.IsSignedIn);
        Assert.AreEqual(1, stub.Calls);
    }

    // --- Nothing leaks ----------------------------------------------------------------------------------------

    [TestMethod]
    public void Nothing_prints_the_token()
    {
        var account = SignedIn();
        var login = new LoginResponse { SessionId = "s", DeviceToken = FirstToken };

        var text = string.Join("|", account, login, new DeviceTokenRequest { DeviceToken = FirstToken }, account.Detach(), new GameSession("s", "args"));

        Assert.IsFalse(text.Contains(FirstToken));
    }

    [TestMethod]
    public async Task The_http_log_has_no_token_not_even_on_a_failure()
    {
        var target = new MemoryTarget("tokens") { Layout = "${message} ${exception:format=ToString}" };
        var previous = LogManager.Configuration;
        var configuration = new LoggingConfiguration();
        configuration.AddRule(LogLevel.Trace, LogLevel.Fatal, target);
        LogManager.Configuration = configuration;

        try
        {
            var account = SignedIn();
            var answers = new Queue<Func<HttpResponseMessage>>(
            [
                () => Granted("s2", SecondToken),
                () => throw new HttpRequestException("Connection refused"),
                () => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            ]);

            var stub = new StubHandler(_ => answers.Dequeue()());
            using var client = new HttpClient(new HttpLoggingHandler(new TransportPolicyHandler(stub)));

            await account.TradeAsync(client, BaseUrl);
            await account.TradeAsync(client, BaseUrl);
            await account.TradeAsync(client, BaseUrl);

            var log = string.Join(Environment.NewLine, target.Logs);

            Assert.IsTrue(log.Contains("/session"), "The test did capture the HTTP log.");

            foreach (var token in new[] { FirstToken, SecondToken, ThirdToken })
                Assert.IsFalse(log.Contains(token), "A device token is in the log.");
        }
        finally
        {
            LogManager.Configuration = previous;
        }
    }

    private sealed class DelayedHandler(Func<Task<HttpResponseMessage>> respond, Action<HttpRequestMessage>? seen = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seen?.Invoke(request);

            // The first call waits for the test; later ones (a logout) answer at once.
            return request.RequestUri!.AbsolutePath == "/session" ? await respond() : new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}