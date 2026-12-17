using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher.Tests;

/// <summary>
/// Answers every request with a fixed function, and remembers the last request and its body.
/// </summary>
internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public HttpRequestMessage? LastRequest { get; private set; }
    public string? LastBody { get; private set; }
    public int Calls { get; private set; }

    /// <summary>Every request, in order: the address and the body.</summary>
    public List<(string Url, string? Body)> Sent { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        LastRequest = request;
        LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        Sent.Add((request.RequestUri!.ToString(), LastBody));

        return respond(request);
    }
}
