// <copyright file="EndpointAuthorizationTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.Auth;

using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Workflow.Api.Auth;
using Xunit;

/// <summary>
/// Every mapped route needs a role policy or an entry in <see cref="AnonymousRoutes"/> (plan 15, T0).
/// </summary>
public sealed class EndpointAuthorizationTests : IClassFixture<EndpointAuthorizationTests.RequiredAuthFactory>
{
    /// <summary>The routes that are open on purpose, also with <c>Api:Auth:Require=true</c>. Think twice before adding one.</summary>
    private static readonly string[] AnonymousRoutes =
    [
        // Load balancers and orchestrators have no credential.
        "GET /api/v1/health",
        "GET /api/v1/health/ready",
        "GET /api/v1/health/live",

        // Monitoring tools. Counters only, and /status leaves out what is for signed-in callers.
        "GET /api/v1/metrics",
        "GET /api/v1/status",

        // How a caller signs in: the key or the refresh token in the body is the credential.
        "POST /api/v1/auth/token",
        "POST /api/v1/auth/refresh",

        // The token in the address is the permission.
        "POST /api/v1/signals/{token}",

        // Other systems call it. A source always has a signature check.
        "POST /messages/{source}",

        // Other systems call it. The webhook's signature check is what protects it.
        "DELETE /webhooks/{webhookId}",
        "GET /webhooks/{webhookId}",
        "HEAD /webhooks/{webhookId}",
        "OPTIONS /webhooks/{webhookId}",
        "PATCH /webhooks/{webhookId}",
        "POST /webhooks/{webhookId}",
        "PUT /webhooks/{webhookId}",
    ];

    private const string SigningKey = "test-signing-key-that-is-at-least-32-bytes-long!!";

    private readonly RequiredAuthFactory factory;

    public EndpointAuthorizationTests(RequiredAuthFactory factory) => this.factory = factory;

    [Fact]
    public void EveryRoute_HasANamedPolicy_OrIsListedAsAnonymous()
    {
        var open = this.Routes().Where(r => !HasPolicy(r.Endpoint)).Select(r => r.Name);

        open.Should().BeEquivalentTo(
            AnonymousRoutes,
            "a new route needs RequireAuthorization(AuthConstants.…), or an entry in AnonymousRoutes if it is meant to be open");
    }

    [Fact]
    public async Task EveryRouteThatIsNotListed_RefusesACallerWithoutACredential()
    {
        var client = this.factory.CreateClient();
        var answered = new List<string>();
        var routes = this.Routes().Where(r => !AnonymousRoutes.Contains(r.Name)).ToList();
        foreach (var route in routes)
        {
            using var request = new HttpRequestMessage(new HttpMethod(route.Method), SampleAddress(route.Endpoint));
            if (route.Method is "POST" or "PUT")
            {
                request.Content = JsonContent.Create(new { });
            }

            using var response = await client.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                answered.Add($"{route.Name} → {(int)response.StatusCode}");
            }
        }

        routes.Should().HaveCountGreaterThan(50, "otherwise this test looks at the wrong thing");
        string.Join(", ", answered).Should().BeEmpty();
    }

    [Theory]
    [InlineData("GET", "/api/database/connections")]
    [InlineData("GET", "/api/database/connections/none")]
    [InlineData("GET", "/api/database/catalog/none")]
    [InlineData("GET", "/api/webhooks")]
    [InlineData("GET", "/api/webhooks/none")]
    public async Task AViewer_MayRead(string method, string address)
        => (await this.SendAsync(AuthConstants.ViewerRole, method, address)).Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound);

    [Theory]
    [InlineData("POST", "/api/database/connections")]
    [InlineData("DELETE", "/api/database/connections/none")]
    [InlineData("POST", "/api/database/linq/validate")]
    [InlineData("POST", "/api/database/linq/preview")]
    [InlineData("POST", "/api/database/linq/preview-live")]
    [InlineData("POST", "/api/database/linq/compile")]
    [InlineData("POST", "/api/database/catalog/none/import")]
    [InlineData("PUT", "/api/database/catalog/none/orders")]
    [InlineData("DELETE", "/api/database/catalog/none/orders")]
    [InlineData("POST", "/api/transform/script/validate")]
    [InlineData("POST", "/api/transform/script/preview")]
    [InlineData("POST", "/api/transform/script/compile")]
    [InlineData("POST", "/api/webhooks")]
    [InlineData("PUT", "/api/webhooks/none")]
    [InlineData("DELETE", "/api/webhooks/none")]
    public async Task OnlyADeveloper_MayChangeThingsAndRunCode(string method, string address)
    {
        (await this.SendAsync(AuthConstants.ViewerRole, method, address)).Should().Be(HttpStatusCode.Forbidden);

        // The compile routes also want this header, and answer 403 without it.
        var developer = await this.SendAsync(AuthConstants.DeveloperRole, method, address, ("X-Trusted-Author", "true"));
        developer.Should().NotBe(HttpStatusCode.Unauthorized).And.NotBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task OnlyAnAdmin_SeesAConnectionString()
    {
        const string Secret = "Host=db;Password=hunter2";
        var developer = this.ClientFor(AuthConstants.DeveloperRole);
        (await developer.PostAsJsonAsync("/api/database/connections", new { id = "t0-reveal", providerKey = "postgres", connectionString = Secret }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var refused = await developer.GetAsync("/api/database/connections/t0-reveal?reveal=true");
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync()).Should().NotContain("hunter2");
        (await developer.GetAsync("/api/database/connections/none?reveal=true")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await developer.GetStringAsync("/api/database/connections/t0-reveal?reveal=false")).Should().Contain("***").And.NotContain("hunter2");
        (await developer.GetStringAsync("/api/database/connections/t0-reveal")).Should().Contain("***").And.NotContain("hunter2");

        var shown = await this.ClientFor(AuthConstants.AdminRole).GetFromJsonAsync<JsonElement>("/api/database/connections/t0-reveal?reveal=true");
        shown.GetProperty("connectionString").GetString().Should().Be(Secret);
    }

    [Fact]
    public async Task TheWebhookTrigger_StaysOpen()
    {
        var response = await this.factory.CreateClient().PostAsJsonAsync("/webhooks/unknown", new { });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Status_TellsOnlySignedInCallersHowTheServerIsSecured()
    {
        string[] details = ["dataProtection", "outboundHttp", "spill"];

        var anonymous = await this.factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/status");
        anonymous.TryGetProperty("version", out _).Should().BeTrue();
        details.Where(d => anonymous.TryGetProperty(d, out _)).Should().BeEmpty();

        // With an API key, a sign-in with one, and a JWT: the route has no policy, so nothing signs a JWT in for it.
        var jwt = this.factory.CreateClient();
        jwt.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Jwt(AuthConstants.ViewerRole));
        var session = this.factory.CreateClient();
        var signIn = await session.PostAsJsonAsync("/api/v1/auth/token", new { apiKey = AuthConstants.ViewerRole + "-key" });
        var token = (await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        session.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        foreach (var client in new[] { this.ClientFor(AuthConstants.ViewerRole), session, jwt })
        {
            var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/status");
            details.Where(d => !status.TryGetProperty(d, out _)).Should().BeEmpty();
        }
    }

    // AllowAnonymous wins over a policy. A policy without a name is the default one, which ignores Api:Auth:Require.
    private static bool HasPolicy(RouteEndpoint endpoint)
        => endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
           && endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => !string.IsNullOrEmpty(a.Policy));

    private static string SampleAddress(RouteEndpoint endpoint)
    {
        var address = "/" + endpoint.RoutePattern.RawText!.Trim('/');
        foreach (var parameter in endpoint.RoutePattern.Parameters)
        {
            var constraint = parameter.ParameterPolicies.Select(p => p.Content).FirstOrDefault();
            var value = constraint switch
            {
                "guid" => Guid.NewGuid().ToString(),
                "int" => "1",
                _ => "x",
            };
            address = address.Replace(constraint is null ? $"{{{parameter.Name}}}" : $"{{{parameter.Name}:{constraint}}}", value, StringComparison.Ordinal);
        }

        return address;
    }

    private static string Jwt(string role)
        => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: "dotflow-test",
            audience: "dotflow-api",
            claims: [new Claim(ClaimTypes.Role, role), new Claim(JwtRegisteredClaimNames.Sub, "jwt-user")],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256)));

    private List<(string Name, string Method, RouteEndpoint Endpoint)> Routes()
    {
        // A route without methods, such as the hub, accepts all of them.
        this.factory.CreateClient();
        return this.factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(s => s.Endpoints)
            .Distinct()
            .OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Select(m => ($"{m} /{e.RoutePattern.RawText!.Trim('/')}", m, e)))
            .ToList();
    }

    private HttpClient ClientFor(string role)
    {
        var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeader, role + "-key");
        return client;
    }

    private async Task<HttpStatusCode> SendAsync(string role, string method, string address, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), address);
        if (method is "POST" or "PUT")
        {
            request.Content = JsonContent.Create(new { });
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }

        using var response = await this.ClientFor(role).SendAsync(request);
        return response.StatusCode;
    }

    /// <summary>A server that requires a sign-in, with one key per role.</summary>
    public sealed class RequiredAuthFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var settings = new Dictionary<string, string?>
            {
                ["Persistence:Provider"] = "sqlite",
                ["Persistence:ConnectionString"] = TestSqlite.InMemory(),
                ["Api:Auth:Require"] = "true",
                ["Api:Auth:Jwt:SigningKey"] = SigningKey,
                ["Api:Auth:Jwt:Issuer"] = "dotflow-test",
                ["Api:Auth:Jwt:Audience"] = "dotflow-api",
            };
            string[] roles = [AuthConstants.ViewerRole, AuthConstants.DeveloperRole, AuthConstants.AdminRole];
            for (var i = 0; i < roles.Length; i++)
            {
                settings[$"Api:Auth:ApiKeys:{i}:KeyHash"] = ApiKeyHasher.Hash(roles[i] + "-key");
                settings[$"Api:Auth:ApiKeys:{i}:CallerId"] = roles[i];
                settings[$"Api:Auth:ApiKeys:{i}:Roles:0"] = roles[i];
            }

            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        }
    }
}
