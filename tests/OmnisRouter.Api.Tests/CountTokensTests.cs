using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Api.Auth;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;

namespace OmnisRouter.Api.Tests;

public class CountTokensTests
{
    private static HttpRequestMessage Build(string body, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages/count_tokens")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (token is not null)
        {
            request.Headers.Authorization = new("Bearer", token);
        }
        return request;
    }

    private static OmnisApiFactory Seeded()
    {
        var factory = new OmnisApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
        db.RouterTokens.Add(new RouterToken
        {
            Id = "t",
            TenantId = "default",
            HashedToken = RouterTokenHasher.Hash("tok"),
            Name = "t",
            CreatedAt = DateTimeOffset.UnixEpoch,
        });
        db.SaveChanges();
        return factory;
    }

    [Fact]
    public async Task Returns_a_local_estimate()
    {
        using var factory = Seeded();
        var client = factory.CreateClient();
        using var request = Build("""{"model":"claude-haiku-4-5","messages":[{"role":"user","content":"twelve chars"}]}""", "tok");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("input_tokens").GetInt32() > 0);
    }

    [Fact]
    public async Task Requires_a_router_token()
    {
        using var factory = Seeded();
        var client = factory.CreateClient();
        using var request = Build("""{"messages":[]}""", null);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Rejects_a_body_that_is_not_json()
    {
        using var factory = Seeded();
        var client = factory.CreateClient();
        using var request = Build("not json", "tok");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
