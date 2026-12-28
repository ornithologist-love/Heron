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

    [Fact]
    public async Task BalancePreservesWalletsAndAvailability()
    {
        using var client = new HttpClient(new Fixture(request =>
        {
            Assert.Equal("/user/balance", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                {"is_available":false,"balance_infos":[{"currency":"CNY","total_balance":"1.0120","granted_balance":"0.01","topped_up_balance":"1.0020"},
                {"currency":"USD","total_balance":"0.00","granted_balance":"0.00","topped_up_balance":"0.00"}]}
                """) };
        }));
        var result = await new DeepSeekAPI(client).Balance(FixtureKey, default);
        Assert.False(result.IsAvailable);
        Assert.Equal(new DeepSeekWallet("CNY", "1.0120", "0.01", "1.0020"), result.BalanceInfos[0]);
        Assert.Equal("USD", result.BalanceInfos[1].Currency);
    }

    [Fact]
    public async Task ModelsReturnDistinctValidIDs()
    {
        using var client = new HttpClient(new Fixture(request =>
        {
            Assert.Equal("/models", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                {"data":[{"id":"example-one"},{"id":"example-one"},{"id":"example.two"},{"id":2},{"id":""}]}
                """) };
        }));
        Assert.Equal(new[] { "example-one", "example.two" }, await new DeepSeekAPI(client).Models(FixtureKey, default));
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

    [Fact]
    public void BundledTemplateKeepsEndpointAndModelOverrides()
    {
        using var doc = JsonDocument.Parse("""
            {"schema_version":1,"providers":{"codebuddy":{"template":"codebuddy","integration":"sample-product",
             "base_url":"https://example.org/v2/","default_model":"claude-sonnet-5",
             "models":[{"id":"claude-sonnet-5","context_window":300000}]} }}
            """);
        var model = ModelProvider.Resolve(CodeBuddyProvider.ExpandProductCatalog(doc.RootElement), "codebuddy", "default");
        var plain = ModelProvider.Resolve(CodeBuddyProvider.PublicCatalog(new("https://example.org/public/", [model.Model])), "codebuddy", "default");
        Assert.Equal("/v2/", model.Endpoint.AbsolutePath);
        Assert.Equal(plain.API, model.API);
        Assert.Equal(300000, model.Window);
        Assert.NotNull(plain.Output);
        Assert.Equal(plain.Output, model.Output);
        Assert.Single(model.ModelLimits!);
    }
}
