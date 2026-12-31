using System.Net;
using System.Security.Cryptography;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Desktop;
using NetworkMonitor.Server;
using NetworkMonitor.Server.Security;
using NetworkMonitor.Server.Storage;
using Xunit;

namespace NetworkMonitor.Tests;

/// <summary>Signing in with a real sign-in provider's protocol, played by a small web server.</summary>
public sealed class SignInTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Provider : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "one" };
        private Dictionary<string, string> _asked = [];

        public string Url { get; private set; } = "";
        public Dictionary<string, object> Claims { get; } = new() { ["sub"] = "42", ["preferred_username"] = "maria", ["roles"] = new[] { "other", "nms-operators" } };
        public string Audience { get; set; } = "nms";
        public string? Nonce { get; set; }
        public SecurityKey? SignWith { get; set; }

        private Provider()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            _app.MapGet("/.well-known/openid-configuration", () => Results.Json(new Dictionary<string, object>
            {
                ["issuer"] = Url, ["authorization_endpoint"] = Url + "/authorize", ["token_endpoint"] = Url + "/token", ["jwks_uri"] = Url + "/keys",
            }));
            _app.MapGet("/keys", () =>
            {
                var key = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(_key.Rsa.ExportParameters(false)) { KeyId = _key.KeyId });
                return Results.Json(new { keys = new[] { new { kty = key.Kty, kid = key.Kid, n = key.N, e = key.E, use = "sig" } } });
            });
            _app.MapGet("/authorize", (HttpContext http) =>
            {
                _asked = http.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString());
                return Results.Redirect($"{_asked["redirect_uri"]}?code=secret-code&state={Uri.EscapeDataString(_asked["state"])}");
            });
            _app.MapPost("/token", async (HttpContext http) =>
            {
                var form = await http.Request.ReadFormAsync();
                var challenge = Base64UrlEncoder.Encode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
                if (form["code"] != "secret-code" || challenge != _asked["code_challenge"] || form["redirect_uri"] != _asked["redirect_uri"])
                    return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = Url, Audience = Audience, Expires = DateTime.UtcNow.AddMinutes(5), Claims = new Dictionary<string, object>(Claims) { ["nonce"] = Nonce ?? _asked["nonce"] },
                    SigningCredentials = new(SignWith ?? _key, SignWith is SymmetricSecurityKey ? "HS256" : "RS256"),
                });
                return Results.Json(new { id_token = token, token_type = "Bearer" });
            });
        }

        public static async Task<Provider> StartAsync()
        {
            var provider = new Provider();
            await provider._app.StartAsync();
            provider.Url = provider._app.Urls.Single();
            return provider;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private static async Task<string> SignIn(CompanySignIn company, Accounts accounts)
    {
        // The browser only follows the redirect to the app.
        using var browser = new HttpClient();
        var login = await BrowserSignIn.RunAsync((await company.InfoAsync(Ct))!, address =>
        {
            _ = browser.GetAsync(address, Ct);
            return Task.CompletedTask;
        }, Ct);
        var (user, problem) = await company.CheckAsync(login, Ct);
        LoginResponse? session = null;
        if (user is not null) (session, problem) = await accounts.LoginCompanyAsync(user, "127.0.0.1", Ct);
        return session is null ? problem! : $"{session.Name} {session.Role}";
    }

    private static async Task<(CompanySignIn, Accounts, ConfigStore)> Create(NpgsqlDataSource db, string authority)
    {
        var folder = Directory.CreateTempSubdirectory("nms-sign-in-").FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "system.yaml"), $$"""
            system:
              companySignIn:
                authority: {{authority}}
                clientId: nms
                roles: { operator: [nms-operators], admin: [nms-admins] }
            """, Ct);
        var options = new ServerOptions { NodeId = "a", Url = new("http://127.0.0.1"), Database = "", ClusterKey = new('k', 32), ConfigFolder = folder, AdminPassword = "first-password" };
        var config = new ConfigStore(db, options, NullLogger<ConfigStore>.Instance);
        await config.StartAsync(Ct);
        var accounts = new Accounts(db, options, NullLogger<Accounts>.Instance);
        await accounts.CreateFirstAdminAsync(Ct);
        var http = new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        return (new(config, http, NullLogger<CompanySignIn>.Instance), accounts, config);
    }

    [Fact]
    public async Task ACompanyAccountGetsItsRoleAndNeverSomeoneElsesAccount()
    {
        await using var db = await postgres.CreateDatabase();
        await using var provider = await Provider.StartAsync();
        var (company, accounts, _) = await Create(db, provider.Url);

        Assert.Equal("maria Operator", await SignIn(company, accounts));
        provider.Claims["preferred_username"] = "renamed";
        provider.Claims["roles"] = new[] { "nms-operators", "nms-admins" };
        Assert.Equal("maria Admin", await SignIn(company, accounts));   // the same person, with a new role

        provider.Claims["sub"] = "43";
        provider.Claims["preferred_username"] = "admin";
        Assert.Equal("admin (company) Admin", await SignIn(company, accounts));   // not the local administrator

        provider.Claims["roles"] = "something else";
        Assert.StartsWith("Your company account has no access", await SignIn(company, accounts));

        // There is no password that opens such an account, and none can be set.
        var actor = new Actor("admin", "");
        Assert.Null(await accounts.LoginAsync(new("maria", ""), "", Ct));
        Assert.NotNull(await accounts.SaveAsync("maria", new("a-long-password", Role.Admin, false), actor, Ct));
        Assert.Null(await accounts.SaveAsync("maria", new(null, Role.Viewer, true), actor, Ct));
        Assert.Contains(await accounts.ListAsync(Ct), u => u is { Name: "maria", Role: Role.Admin, Disabled: true, Company: true });
        (provider.Claims["sub"], provider.Claims["roles"]) = ("42", "nms-admins");
        Assert.Equal("Your account is blocked.", await SignIn(company, accounts));

        // Even with an administrator from the company, one with a password has to remain.
        Assert.NotNull(await accounts.SaveAsync("admin", new(null, Role.Viewer, false), actor, Ct));
    }

    [Fact]
    public async Task ForgedOrMisdirectedTokensAreRefused()
    {
        await using var db = await postgres.CreateDatabase();
        await using var provider = await Provider.StartAsync();
        var (company, accounts, _) = await Create(db, provider.Url);
        const string refused = "The company sign-in did not work";

        provider.Audience = "another-app";
        Assert.StartsWith(refused, await SignIn(company, accounts));
        (provider.Audience, provider.Nonce) = ("nms", "of-an-earlier-sign-in");
        Assert.StartsWith(refused, await SignIn(company, accounts));
        (provider.Nonce, provider.SignWith) = (null, new RsaSecurityKey(RSA.Create(2048)) { KeyId = "one" });
        Assert.StartsWith(refused, await SignIn(company, accounts));
        provider.SignWith = new SymmetricSecurityKey(new byte[32]) { KeyId = "one" };
        Assert.StartsWith(refused, await SignIn(company, accounts));
        provider.SignWith = null;
        Assert.Equal("maria Operator", await SignIn(company, accounts));
        var stolen = new CompanyLogin("secret-code", "a-guessed-verifier", "a-nonce-of-16-chars", "http://localhost:1");
        Assert.StartsWith(refused, (await company.CheckAsync(stolen, Ct)).Problem);
    }

    [Fact]
    public async Task AnAnswerWithoutTheRightStateIsIgnored()
    {
        using var browser = new HttpClient();
        var info = new CompanySignInInfo("Company", "https://login.example.com/authorize?tenant=1", "nms", "openid", "http://localhost/callback");
        var login = await BrowserSignIn.RunAsync(info, async address =>
        {
            var asked = HttpUtility.ParseQueryString(address.Query);
            Assert.Equal("1", asked["tenant"]);
            var back = asked["redirect_uri"]!;
            Assert.EndsWith("/callback", back);
            _ = Task.Run(async () =>
            {
                Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"{back}?code=attacker&state=wrong", Ct)).StatusCode);
                await browser.GetAsync($"{back}?code=right&state={asked["state"]}", Ct);
            }, Ct);
            await Task.CompletedTask;
        }, Ct);
        Assert.Equal("right", login.Code);

        await Assert.ThrowsAsync<ApiException>(() => BrowserSignIn.RunAsync(info, address =>
        {
            var asked = HttpUtility.ParseQueryString(address.Query);
            _ = browser.GetAsync($"{asked["redirect_uri"]}?error=access_denied&state={asked["state"]}", Ct);
            return Task.CompletedTask;
        }, Ct));
    }

    [Fact]
    public async Task PeopleChangeTheirOwnPasswordAndAreSignedOutElsewhere()
    {
        await using var db = await postgres.CreateDatabase();
        var options = new ServerOptions { NodeId = "a", Url = new("http://127.0.0.1"), Database = "", ClusterKey = "", AdminPassword = "first-password" };
        var accounts = new Accounts(db, options, NullLogger<Accounts>.Instance);
        await accounts.CreateFirstAdminAsync(Ct);
        var here = (await accounts.LoginAsync(new("admin", "first-password"), "", Ct))!;
        var elsewhere = (await accounts.LoginAsync(new("admin", "first-password"), "", Ct))!;
        var actor = new Actor("admin", "");

        Assert.NotNull(await accounts.ChangePasswordAsync(here.Token, new("wrong", "second-password"), actor, Ct));
        Assert.NotNull(await accounts.ChangePasswordAsync(here.Token, new("first-password", "short"), actor, Ct));
        Assert.Null(await accounts.ChangePasswordAsync(here.Token, new("first-password", "second-password"), actor, Ct));

        var other = new Accounts(db, options, NullLogger<Accounts>.Instance);   // another server, which remembers no sessions
        Assert.NotNull(await other.CheckAsync(here.Token, Ct));
        Assert.Null(await other.CheckAsync(elsewhere.Token, Ct));
        Assert.Null(await accounts.LoginAsync(new("admin", "first-password"), "", Ct));
        Assert.NotNull(await accounts.LoginAsync(new("admin", "second-password"), "", Ct));
        Assert.NotNull(await accounts.DeleteAsync("admin", actor, Ct));
    }
}
