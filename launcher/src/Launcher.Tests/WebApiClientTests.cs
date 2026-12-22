using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Launcher.Helpers;

namespace Launcher.Tests;

/// <summary>
/// The launcher contract in docs/webapi.md.
/// </summary>
[TestClass]
public class WebApiClientTests
{
    private const string BaseUrl = "https://play.example.com";

    private static HttpResponseMessage Json(HttpStatusCode status, string json, string mediaType = "application/json")
        => new(status) { Content = new StringContent(json, Encoding.UTF8, mediaType) };

    private static (HttpClient Client, StubHandler Stub) Client(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var stub = new StubHandler(respond);
        return (new HttpClient(new TransportPolicyHandler(stub)), stub);
    }

    // ---- answers from a server that is broken or not friendly: never an exception for the dialog ----

    [TestMethod]
    [DataRow("[]")]
    [DataRow("\"text\"")]
    [DataRow("7")]
    [DataRow("null")]
    public async Task A_validation_answer_that_is_not_an_object_is_just_invalid(string body)
    {
        var (client, _) = Client(_ => Json(HttpStatusCode.BadRequest, body));

        var result = await WebApiClient.ChangePasswordAsync(client, BaseUrl, "nate", "hunter22", "hunter23");

        Assert.AreEqual(WebApiStatus.Invalid, result.Status);
    }

    [TestMethod]
    public async Task A_validation_answer_shows_a_few_short_messages_whatever_was_sent()
    {
        var many = string.Join(",", Enumerable.Range(0, 500).Select(i => $"\"{new string('x', 5000)}{i}\""));
        var (client, _) = Client(_ => Json(HttpStatusCode.BadRequest, "{\"errors\":{\"Password\":[" + many + "]}}"));

        var result = await WebApiClient.RegisterAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.Invalid, result.Status);
        Assert.IsTrue(result.Errors.Count <= 8, $"{result.Errors.Count} messages");
        Assert.IsTrue(result.Errors.All(x => x.Length <= 200));
    }

    [TestMethod]
    public async Task An_address_that_is_no_address_is_an_answer_not_an_exception()
    {
        var (client, stub) = Client(_ => Json(HttpStatusCode.OK, "{}"));

        var result = await WebApiClient.LoginAsync(client, "not an address", "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.Unexpected, result.Status);
        Assert.AreEqual(0, stub.Calls, "nothing was sent anywhere");
    }

    [TestMethod]
    public async Task An_answer_in_a_charset_that_does_not_exist_is_an_answer_not_an_exception()
    {
        var (client, _) = Client(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("""{"sessionId":"abc"}""")) };

            response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=no-such-charset");

            return response;
        });

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreNotEqual(WebApiStatus.Ok, result.Status);
    }

    [TestMethod]
    [DataRow("Evergrove", "https://play.evergrove.example/api", "Evergrove (play.evergrove.example)")]
    [DataRow("Evergrove", "https://evil.example:8443", "Evergrove (evil.example)")]
    [DataRow("  Test server ", "http://192.168.1.20:20040", "Test server (192.168.1.20)")]
    [DataRow("Evergrove", "not an address", "Evergrove")]
    [DataRow(null, "https://play.example.com", "? (play.example.com)")]
    public void A_password_dialog_names_the_server_and_the_host_it_sends_to(string? name, string webApiUrl, string expected)
    {
        Assert.AreEqual(expected, SignInTarget.Describe(name, webApiUrl));
    }

    [TestMethod]
    public async Task Login_posts_camel_case_json_to_login()
    {
        var (client, stub) = Client(_ => Json(HttpStatusCode.OK, """{"sessionId":"abc","launchArguments":null}"""));

        await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(HttpMethod.Post, stub.LastRequest!.Method);
        Assert.AreEqual("https://play.example.com/login", stub.LastRequest.RequestUri!.ToString());
        Assert.AreEqual("""{"username":"nate","password":"hunter22"}""", stub.LastBody);
    }

    [TestMethod]
    public async Task Register_posts_to_register_under_a_base_url_with_a_path()
    {
        var (client, stub) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await WebApiClient.RegisterAsync(client, "https://play.example.com/api/", "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.Ok, result.Status);
        Assert.AreEqual("https://play.example.com/api/register", stub.LastRequest!.RequestUri!.ToString());
    }

    [TestMethod]
    public async Task Login_success_returns_the_launch_arguments_unchanged()
    {
        const string launchArguments = "AssetDelivery:IndirectServerAddress=http://assets.example.com/assets Portrait:UploadUrl=https://play.example.com/image/0123abcd";

        var (client, _) = Client(_ => Json(HttpStatusCode.OK, $$"""{"sessionId":"0123456789abcdef","launchArguments":"{{launchArguments}}"}"""));

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.Ok, result.Status);
        Assert.AreEqual("0123456789abcdef", result.Login!.SessionId);
        Assert.AreEqual(launchArguments, result.Login.LaunchArguments);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{"sessionId":""}""")]
    [DataRow("not json")]
    public async Task Login_success_without_a_session_is_unexpected(string body)
    {
        var (client, _) = Client(_ => Json(HttpStatusCode.OK, body));

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.Unexpected, result.Status);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, WebApiStatus.WrongCredentials)]
    [DataRow(HttpStatusCode.Forbidden, WebApiStatus.Banned)]
    [DataRow(HttpStatusCode.InternalServerError, WebApiStatus.ServerDown)]
    [DataRow(HttpStatusCode.BadGateway, WebApiStatus.ServerDown)]
    [DataRow(HttpStatusCode.ServiceUnavailable, WebApiStatus.ServerDown)]
    [DataRow(HttpStatusCode.NotFound, WebApiStatus.Unexpected)]
    [DataRow(HttpStatusCode.Conflict, WebApiStatus.Unexpected)]
    public async Task Login_status_codes(HttpStatusCode status, WebApiStatus expected)
    {
        var (client, _) = Client(_ => new HttpResponseMessage(status));

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(expected, result.Status);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Conflict, WebApiStatus.NameTaken)]
    [DataRow(HttpStatusCode.Unauthorized, WebApiStatus.Unexpected)]
    [DataRow(HttpStatusCode.Forbidden, WebApiStatus.Unexpected)]
    [DataRow(HttpStatusCode.ServiceUnavailable, WebApiStatus.ServerDown)]
    public async Task Register_status_codes(HttpStatusCode status, WebApiStatus expected)
    {
        var (client, _) = Client(_ => new HttpResponseMessage(status));

        var result = await WebApiClient.RegisterAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(expected, result.Status);
    }

    [TestMethod]
    public async Task Too_many_attempts_reads_retry_after_seconds()
    {
        var (client, stub) = Client(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return response;
        });

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "wrong");

        Assert.AreEqual(WebApiStatus.TooManyAttempts, result.Status);
        Assert.AreEqual(TimeSpan.FromSeconds(60), result.RetryAfter);

        // Never retried: every retry would count as another failure.
        Assert.AreEqual(1, stub.Calls);
    }

    [TestMethod]
    public void Retry_after_as_a_date_counts_from_now()
    {
        var now = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero);

        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddMinutes(15));

        Assert.AreEqual(TimeSpan.FromMinutes(15), WebApiClient.GetRetryAfter(response, now));
    }

    [TestMethod]
    public async Task Too_many_attempts_without_retry_after()
    {
        var (client, _) = Client(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        var result = await WebApiClient.RegisterAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.TooManyAttempts, result.Status);
        Assert.IsNull(result.RetryAfter);
    }

    [TestMethod]
    public async Task Validation_problem_messages_are_returned()
    {
        const string problem = """
            {"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,
             "errors":{"Username":["Username must be between 3 and 50 characters long."],
                       "Password":["Password must be between 6 and 100 characters long.","Password can only contain ASCII characters."]}}
            """;

        var (client, _) = Client(_ => Json(HttpStatusCode.BadRequest, problem, "application/problem+json"));

        var result = await WebApiClient.RegisterAsync(client, BaseUrl, "n", "é");

        Assert.AreEqual(WebApiStatus.Invalid, result.Status);
        CollectionAssert.AreEqual(new[]
        {
            "Username must be between 3 and 50 characters long.",
            "Password must be between 6 and 100 characters long.",
            "Password can only contain ASCII characters."
        }, result.Errors.ToArray());
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest, "not json")]
    [DataRow(HttpStatusCode.RequestEntityTooLarge, "")]
    public async Task Invalid_without_readable_errors(HttpStatusCode status, string body)
    {
        var (client, _) = Client(_ => Json(status, body));

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.Invalid, result.Status);
        Assert.AreEqual(0, result.Errors.Count);
    }

    [TestMethod]
    public async Task No_answer_is_server_down()
    {
        var (client, _) = Client(_ => throw new HttpRequestException("Connection refused"));

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.ServerDown, result.Status);
    }

    [TestMethod]
    public async Task Timeout_is_server_down()
    {
        var (client, _) = Client(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        var result = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.ServerDown, result.Status);
    }

    [TestMethod]
    public async Task Password_is_never_sent_over_plain_http_to_the_internet()
    {
        var (client, stub) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await WebApiClient.LoginAsync(client, "http://play.example.com", "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.Insecure, result.Status);
        Assert.AreEqual(0, stub.Calls);
    }

    // ---- POST /password ----

    [TestMethod]
    public async Task Change_password_posts_camel_case_json_to_password()
    {
        var (client, stub) = Client(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var result = await WebApiClient.ChangePasswordAsync(client, "https://play.example.com/api/", "nate", "old-pass", "new-pass");

        Assert.AreEqual(WebApiStatus.Ok, result.Status);
        Assert.IsNull(result.Login);
        Assert.AreEqual(HttpMethod.Post, stub.LastRequest!.Method);
        Assert.AreEqual("https://play.example.com/api/password", stub.LastRequest.RequestUri!.ToString());
        Assert.AreEqual("""{"username":"nate","oldPassword":"old-pass","newPassword":"new-pass"}""", stub.LastBody);
        Assert.IsFalse(stub.LastRequest.RequestUri.Query.Contains("pass"), "passwords never go in the URL");
    }

    [TestMethod]
    [DataRow(HttpStatusCode.NoContent, WebApiStatus.Ok)]
    [DataRow(HttpStatusCode.Unauthorized, WebApiStatus.WrongCredentials)]
    [DataRow(HttpStatusCode.Forbidden, WebApiStatus.Banned)]
    [DataRow(HttpStatusCode.TooManyRequests, WebApiStatus.TooManyAttempts)]
    [DataRow(HttpStatusCode.InternalServerError, WebApiStatus.ServerDown)]
    [DataRow(HttpStatusCode.BadGateway, WebApiStatus.ServerDown)]
    [DataRow(HttpStatusCode.NotFound, WebApiStatus.Unexpected)]
    [DataRow(HttpStatusCode.Conflict, WebApiStatus.Unexpected)]
    [DataRow(HttpStatusCode.OK, WebApiStatus.Unexpected)]
    public async Task Change_password_status_codes(HttpStatusCode status, WebApiStatus expected)
    {
        var (client, _) = Client(_ => new HttpResponseMessage(status));

        var result = await WebApiClient.ChangePasswordAsync(client, BaseUrl, "nate", "old-pass", "new-pass");

        Assert.AreEqual(expected, result.Status);
    }

    [TestMethod]
    public async Task A_204_is_not_a_login()
    {
        var (client, _) = Client(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var login = await WebApiClient.LoginAsync(client, BaseUrl, "nate", "hunter22");
        var register = await WebApiClient.RegisterAsync(client, BaseUrl, "nate", "hunter22");

        Assert.AreEqual(WebApiStatus.Unexpected, login.Status);
        Assert.AreEqual(WebApiStatus.Unexpected, register.Status);
    }

    [TestMethod]
    public async Task Change_password_reads_retry_after_and_never_retries()
    {
        var (client, stub) = Client(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return response;
        });

        var result = await WebApiClient.ChangePasswordAsync(client, BaseUrl, "nate", "wrong", "new-pass");

        Assert.AreEqual(WebApiStatus.TooManyAttempts, result.Status);
        Assert.AreEqual(TimeSpan.FromSeconds(60), result.RetryAfter);

        // Every retry would count as another failed login.
        Assert.AreEqual(1, stub.Calls);
    }

    [TestMethod]
    public async Task Change_password_returns_the_servers_messages_for_a_refused_new_password()
    {
        const string problem = """
            {"title":"One or more validation errors occurred.","status":400,
             "errors":{"NewPassword":["Password must be between 6 and 100 characters long."]}}
            """;

        var (client, _) = Client(_ => Json(HttpStatusCode.BadRequest, problem, "application/problem+json"));

        var result = await WebApiClient.ChangePasswordAsync(client, BaseUrl, "nate", "old-pass", "x");

        Assert.AreEqual(WebApiStatus.Invalid, result.Status);
        CollectionAssert.AreEqual(new[] { "Password must be between 6 and 100 characters long." }, result.Errors.ToArray());
    }

    [TestMethod]
    public async Task Change_password_never_sends_either_password_over_plain_http_to_the_internet()
    {
        var (client, stub) = Client(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var result = await WebApiClient.ChangePasswordAsync(client, "http://play.example.com", "nate", "old-pass", "new-pass");

        Assert.AreEqual(WebApiStatus.Insecure, result.Status);
        Assert.AreEqual(0, stub.Calls);
    }

    [TestMethod]
    public async Task No_answer_to_a_password_change_is_server_down()
    {
        var (client, _) = Client(_ => throw new HttpRequestException("Connection refused"));

        var result = await WebApiClient.ChangePasswordAsync(client, BaseUrl, "nate", "old-pass", "new-pass");

        Assert.AreEqual(WebApiStatus.ServerDown, result.Status);
    }

    [TestMethod]
    [DataRow(null, "a few minutes")]
    [DataRow(0, "a few minutes")]
    [DataRow(1, "1 second")]
    [DataRow(45, "45 seconds")]
    [DataRow(60, "1 minute")]
    [DataRow(61, "2 minutes")]
    [DataRow(900, "15 minutes")]
    public void Format_wait(int? seconds, string expected)
    {
        TimeSpan? wait = seconds is null ? null : TimeSpan.FromSeconds(seconds.Value);

        Assert.AreEqual(expected, WebApiClient.FormatWait(wait));
    }
}
