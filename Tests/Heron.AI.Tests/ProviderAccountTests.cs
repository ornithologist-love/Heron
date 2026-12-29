using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Xunit;

[Anchor("Source/AI/Docs/guides/provider-catalog.md#deepseek-账号")]
public sealed class DeepSeekAccountTests
{
    private const string FixtureKey = "fixture-key-only";
    private sealed class Fixture(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("api.deepseek.com", request.RequestUri?.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(FixtureKey, request.Headers.Authorization?.Parameter);
            return Task.FromResult(respond(request));
        }
    }

    [Theory]
    [InlineData(401, "invalid-key")]
    [InlineData(402, "insufficient-balance")]
    [InlineData(429, "rate-limited")]
    public async Task AccountEndpointsReportSafeDistinctErrors(int status, string code)
    {
        using var client = new HttpClient(new Fixture(_ => new((HttpStatusCode)status) { Content = new StringContent(FixtureKey) }));
        var api = new DeepSeekAPI(client);
        foreach (Func<Task> operation in new Func<Task>[] { () => api.Models(FixtureKey, default), () => api.Balance(FixtureKey, default) })
        {
            var error = await Assert.ThrowsAsync<DeepSeekAPIError>(operation);
            Assert.Equal((status, code), (error.Status, error.Code));
            Assert.DoesNotContain(FixtureKey, error.ToString());
        }
    }
}

[Anchor("Source/AI/Docs/guides/provider-catalog.md#codebuddy")]
public sealed class CodeBuddyProviderTests
{
    [Theory]
    [InlineData("bearer")]
    [InlineData("x-api-key")]
    public async Task ConfiguredProtocolSendsExactlyOneCredentialOnlyToChat(string auth)
    {
        var config = new CodeBuddyConfig("https://example.org/v2/", ["fixture-model"], Auth: auth);
        var model = ModelProvider.Resolve(CodeBuddyProvider.PublicCatalog(config), "codebuddy", "default");
        var fixture = new ChatFixture();
        using var client = new HttpClient(CodeBuddyProvider.Wire(model.Endpoint, auth, "fixture-key", fixture));
        using var sdk = model.CreateClient("placeholder", client);
        var error = await Assert.ThrowsAsync<System.ClientModel.ClientResultException>(async () => await sdk.GetResponseAsync("fixture prompt"));
        Assert.DoesNotContain("fixture-key", error.ToString());
        Assert.Equal(model.Model, fixture.Model);
        Assert.Equal(auth == "bearer" ? "fixture-key" : null, fixture.Bearer);
        Assert.Equal(auth == "x-api-key" ? "fixture-key" : null, fixture.Key);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.PostAsync("https://other.example.org/chat/completions", null));
    }

    private sealed class ChatFixture : HttpMessageHandler
    {
        public string? Model, Bearer, Key;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/v2/chat/completions", request.RequestUri!.AbsolutePath);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Model = doc.RootElement.GetProperty("model").GetString();
            Bearer = request.Headers.Authorization?.Parameter;
            Key = request.Headers.TryGetValues("X-Api-Key", out var values) ? Assert.Single(values) : null;
            return new(HttpStatusCode.BadRequest) { Content = new StringContent("fixture-key") };
        }
    }
}
