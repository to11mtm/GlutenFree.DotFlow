// <copyright file="KeycloakTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Processes.Core;
using Processes.Store;
using Testcontainers.Keycloak;

/// <summary>Single sign-on with a real sign-in server: the whole way, as a browser goes it. Needs Docker.</summary>
[Trait("Category", "Docker")]
public sealed class KeycloakTests : IAsyncLifetime
{
    // A company with two people. Its names for groups are assigned to ours in the settings below.
    private const string Realm = """
        {
          "realm": "company", "enabled": true, "sslRequired": "none",
          "groups": [{ "name": "buyers" }, { "name": "others" }],
          "users": [
            { "username": "anna", "enabled": true, "emailVerified": true, "firstName": "Anna", "lastName": "Berg", "email": "anna@example.com", "groups": ["/buyers"], "credentials": [{ "type": "password", "value": "anna", "temporary": false }] },
            { "username": "eve", "enabled": true, "emailVerified": false, "firstName": "Eve", "lastName": "Low", "email": "boss@example.com", "groups": ["/others"], "credentials": [{ "type": "password", "value": "eve", "temporary": false }] }
          ],
          "clients": [{
            "clientId": "processes", "secret": "for this test only", "enabled": true, "standardFlowEnabled": true, "directAccessGrantsEnabled": false,
            "redirectUris": ["{url}sign-in/callback/company"], "attributes": { "pkce.code.challenge.method": "S256" },
            "protocolMappers": [{ "name": "groups", "protocol": "openid-connect", "protocolMapper": "oidc-group-membership-mapper", "config": { "full.path": "false", "claim.name": "groups", "id.token.claim": "true", "access.token.claim": "false", "userinfo.token.claim": "true" } }]
          }]
        }
        """;

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("processes-");
    private readonly string url = $"http://127.0.0.1:{FreePort()}/";
    private KeycloakContainer keycloak = null!;
    private TestServer server = null!;

    /// <inheritdoc/>
    public async Task InitializeAsync()
    {
        this.keycloak = new KeycloakBuilder("quay.io/keycloak/keycloak:26.4")
            .WithResourceMapping(Encoding.UTF8.GetBytes(Realm.Replace("{url}", this.url, StringComparison.Ordinal)), "/opt/keycloak/data/import/company.json")
            .WithCommand("--import-realm").Build();
        await this.keycloak.StartAsync();
        this.server = new TestServer(
            ("Database:Kind", "sqlite"),
            ("Database:File", Path.Combine(this.folder.FullName, "p.db")),
            ("PublicUrl", this.url),
            ("SignIn:Accounts:Enabled", "false"),
            ("SignIn:Sso:company:Text", "Company account"),
            ("SignIn:Sso:company:Authority", new Uri(new Uri(this.keycloak.GetBaseAddress().Replace("localhost", "127.0.0.1", StringComparison.Ordinal)), "realms/company").AbsoluteUri),
            ("SignIn:Sso:company:ClientId", "processes"),
            ("SignIn:Sso:company:ClientSecret", "for this test only"),
            ("Groups:data-owners:0", "company:buyers"));

        // Tokens are checked against the clock.
        this.server.Time.Now = DateTimeOffset.UtcNow;
        this.server.UseKestrel(new Uri(this.url).Port);
        this.server.StartServer();
    }

    /// <inheritdoc/>
    public async Task DisposeAsync()
    {
        await this.server.DisposeAsync();
        await this.keycloak.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        this.folder.Delete(recursive: true);
    }

    [Fact]
    public async Task SomebodyFromTheCompany_SignsInThere_AndDecidesHere()
    {
        var id = await (await this.server.SystemAsync()).AskAsync(Talk.Import("k"));
        using var anna = this.Browser();
        (await anna.Get("api/v1/sign-in")).Body.Each("ways", "path").Should().Equal("/api/v1/sign-in/sso/company");

        var callback = await EnterAsync(anna, "anna", $"/api/v1/me/tasks/{id}");
        using (var back = await anna.GetAsync(callback))
        {
            ((int)back.StatusCode, back.Headers.Location?.OriginalString).Should().Be((302, $"/api/v1/me/tasks/{id}"), await back.Content.ReadAsStringAsync());
        }

        var me = (await anna.Get("api/v1/me")).Body;
        (me.Text("name"), me.GetProperty("verified").GetBoolean()).Should().Be(("Anna Berg", true));
        (await anna.AnswerAsync(id, "approve")).Status.Should().Be(200, "her group there is one of those who decide here");
        var known = (await new PeopleStore(this.server.Database, "default").ListAsync(10)).Should().ContainSingle().Subject;
        known.Email.Should().Be("anna@example.com");
        known.Seat.Groups.Should().BeEquivalentTo([new GroupRef("company", "buyers"), new GroupRef("local", "data-owners")]);

        // Somebody else has a link that was meant for her browser.
        using var thief = this.Browser();
        (await thief.GetAsync(callback)).Headers.Location!.OriginalString.Should().Be("/sign-in?problem=failed");
        (await thief.Get("api/v1/me")).Status.Should().Be(401);
        using (var twice = await anna.GetAsync(callback))
        {
            twice.Headers.Location!.OriginalString.Should().Be("/sign-in?problem=failed", "and it works once");
        }

        using var eve = this.Browser();
        (await eve.GetAsync(await EnterAsync(eve, "eve", "//evil.example"))).Headers.Location!.OriginalString.Should().Be("/");
        (await eve.Get("api/v1/me/inbox")).Body.Each("tasks", "id").Should().BeEmpty();
        (await new PeopleStore(this.server.Database, "default").ListAsync(10, "Eve")).Should().ContainSingle().Which.Email.Should().BeNull("she only says that it is hers");
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private HttpClient Browser() => new(new LikeABrowser()) { BaseAddress = new Uri(this.url) };

    // Goes to the company's page, fills it in, and returns the address that it sends the browser back to.
    private static async Task<string> EnterAsync(HttpClient browser, string name, string returnTo)
    {
        using var away = await browser.GetAsync($"api/v1/sign-in/sso/company?returnTo={Uri.EscapeDataString(returnTo)}");
        away.StatusCode.Should().Be(HttpStatusCode.Redirect, await away.Content.ReadAsStringAsync());

        // The request itself went to Keycloak directly, so nobody can change it on the way. Keycloak insists on PKCE (see the realm).
        away.Headers.Location!.Query.Should().Contain("request_uri=");
        var page = await browser.GetAsync(away.Headers.Location);
        for (var i = 0; i < 5 && page.Headers.Location is { } further; i++)
        {
            page = await browser.GetAsync(further);
        }

        var html = await page.Content.ReadAsStringAsync();
        var action = WebUtility.HtmlDecode(Regex.Match(html, "action=\"([^\"]+)\"").Groups[1].Value);
        action.Should().NotBeEmpty("{0} {1} {2}", page.StatusCode, page.Headers.Location, html);
        using var form = new FormUrlEncodedContent([new("username", name), new("password", name)]);
        using var entered = await browser.PostAsync(action, form);
        entered.StatusCode.Should().Be(HttpStatusCode.Redirect, await entered.Content.ReadAsStringAsync());
        return entered.Headers.Location!.OriginalString;
    }

    // Browsers send cookies marked "secure" to the computer itself also without https. .NET doesn't.
    private sealed class LikeABrowser : DelegatingHandler
    {
        private readonly CookieContainer cookies = new();

        public LikeABrowser() => this.InnerHandler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = this.cookies };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            foreach (var cookie in this.cookies.GetAllCookies().Cast<Cookie>())
            {
                cookie.Secure = false;
            }

            return response;
        }
    }
}
