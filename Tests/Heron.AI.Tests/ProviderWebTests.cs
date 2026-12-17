using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Xunit;

namespace Heron.AI.Tests;

[Anchor("Source/AI/Docs/architecture/ARCHITECTURE.md")]
public sealed class ProviderWebTests
{
    [Fact]
    public async Task SearchAndFetchAcrossBindingsShareOneTurnLimitEvenWhenRequestsFail()
    {
        int sent = 0;
        var endpoint = new Uri("https://example.test/");
        ProviderWeb Binding() => ProviderWeb.Create(endpoint, "/web/",
            _ => new FailingHandler(() => Interlocked.Increment(ref sent)))!;

        var limit = new ProviderWeb.TurnLimit();
        var search = Binding().Tools(limit).Single(t => t.Name == "web_search");
        var fetch = Binding().Tools(limit).Single(t => t.Name == "web_fetch");
        var requests = Enumerable.Range(0, ProviderWeb.TurnLimit.Maximum * 3).Select(i => Task.Run(async () =>
            i % 2 == 0 ? await search.InvokeAsync(new() { ["query"] = "sample" }) :
                await fetch.InvokeAsync(new() { ["url"] = "https://example.test/page" }))).ToArray();

        var results = await Task.WhenAll(requests);
        Assert.Equal(ProviderWeb.TurnLimit.Maximum, sent);
        Assert.True(limit.Exhausted);
        Assert.Equal(requests.Length - sent, results.Count(result =>
            JsonSerializer.SerializeToElement(result).TryGetProperty("code", out var code) && code.GetString() == "web_turn_limit"));

        var next = Binding().Tools(new ProviderWeb.TurnLimit()).Single(t => t.Name == "web_search");
        await next.InvokeAsync(new() { ["query"] = "next turn" });
        Assert.Equal(ProviderWeb.TurnLimit.Maximum + 1, sent);
    }

    private sealed class FailingHandler(Action sent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
        }
    }
}
