using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Security;

/// <param name="ExternalId">The issuer and its permanent id for the person. Names can change or be reused.</param>
public sealed record CompanyUser(string ExternalId, string Name, Role Role);

/// <summary>
/// Signs people in with OpenID Connect, such as Microsoft Entra ID or Keycloak. The app opens the browser and
/// receives a code. This server exchanges the code and checks the answer, so the app never decides who someone is.
/// </summary>
public sealed class CompanySignIn(ConfigStore config, IHttpClientFactory http, ILogger<CompanySignIn> log)
{
    // Only signatures that need the provider's private key.
    private static readonly string[] Algorithms = ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"];
    private const string Failed = "The company sign-in did not work. The log of the server says why.";

    private readonly Lock _lock = new();
    private (string Authority, ConfigurationManager<OpenIdConnectConfiguration> Manager)? _metadata;

    private ConfigurationManager<OpenIdConnectConfiguration> Metadata(string authority)
    {
        lock (_lock)
        {
            if (_metadata?.Authority != authority)
                _metadata = (authority, new(authority.TrimEnd('/') + "/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(),
                    new HttpDocumentRetriever(http.CreateClient("company")) { RequireHttps = authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase) }));
            return _metadata.Value.Manager;
        }
    }

    /// <summary>What the app needs to open the browser, or null if this is not set up or the provider cannot be reached.</summary>
    public async Task<CompanySignInInfo?> InfoAsync(CancellationToken ct)
    {
        if (config.Current.System.CompanySignIn is not { } settings) return null;
        try
        {
            var metadata = await Metadata(settings.Authority).GetConfigurationAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            return new(settings.Name, metadata.AuthorizationEndpoint, settings.ClientId, settings.Scopes, settings.RedirectUri);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("The company sign-in is not available: {Reason}", (ex.InnerException ?? ex).Message);
            return null;
        }
    }

    /// <summary>Returns who signed in, or why that was refused.</summary>
    public async Task<(CompanyUser? User, string? Problem)> CheckAsync(CompanyLogin login, CancellationToken ct)
    {
        if (config.Current.System.CompanySignIn is not { } settings) return (null, "The company sign-in is not set up.");
        if (!Uri.TryCreate(login.RedirectUri, UriKind.Absolute, out var redirect) || !redirect.IsLoopback) return (null, Failed);
        try
        {
            var manager = Metadata(settings.Authority);
            var metadata = await manager.GetConfigurationAsync(ct);
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["code"] = login.Code, ["redirect_uri"] = login.RedirectUri,
                ["client_id"] = settings.ClientId, ["code_verifier"] = login.Verifier,
            };
            if (Secrets.Resolve(settings.ClientSecret) is { Length: > 0 } secret) form["client_secret"] = secret;
            using var client = http.CreateClient("company");
            using var response = await client.PostAsync(metadata.TokenEndpoint, new FormUrlEncodedContent(form), ct);
            var answer = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("The company sign-in refused a code ({Status}): {Answer}", (int)response.StatusCode, answer.Length > 500 ? answer[..500] : answer);
                return (null, Failed);
            }
            using var tokens = System.Text.Json.JsonDocument.Parse(answer);
            if (!tokens.RootElement.TryGetProperty("id_token", out var found) || found.GetString() is not { } idToken)
            {
                log.LogWarning("The company sign-in sent no id_token. Its scopes have to include openid.");
                return (null, Failed);
            }

            var result = await Validate(idToken, metadata, settings);
            if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
            {
                // The provider may have changed its keys since they were read.
                manager.RequestRefresh();
                result = await Validate(idToken, await manager.GetConfigurationAsync(ct), settings);
            }
            if (!result.IsValid)
            {
                log.LogWarning("The company sign-in sent a token that is not valid: {Reason}", result.Exception?.Message);
                return (null, Failed);
            }
            var token = (JsonWebToken)result.SecurityToken;
            string? Claim(string type) => token.Claims.FirstOrDefault(c => c.Type == type)?.Value is { Length: > 0 } value ? value : null;
            if (login.Nonce.Length < 16 || Claim("nonce") != login.Nonce)
            {
                log.LogWarning("The company sign-in sent a token for another request.");
                return (null, Failed);
            }

            var name = Claim(settings.NameClaim) ?? Claim("email") ?? Claim("name") ?? token.Subject;
            var values = token.Claims.Where(c => c.Type == settings.RoleClaim).Select(c => c.Value).ToHashSet();
            var roles = settings.Roles.Where(r => r.Value.Any(values.Contains)).Select(r => Enum.Parse<Role>(r.Key, ignoreCase: true)).ToList();
            if (roles.Count == 0)
            {
                log.LogWarning("{Name} has no access: none of the values in the claim '{Claim}' ({Values}) is listed under companySignIn.roles.", name, settings.RoleClaim, string.Join(", ", values));
                return (null, "Your company account has no access to this system. Ask an administrator.");
            }
            return (new($"{token.Issuer}|{token.Subject}", name.Replace('/', '-')[..Math.Min(name.Length, 100)], roles.Max()), null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("The company sign-in failed: {Reason}", (ex.InnerException ?? ex).Message);
            return (null, Failed);
        }
    }

    private static Task<TokenValidationResult> Validate(string token, OpenIdConnectConfiguration metadata, CompanySignInConfig settings) =>
        new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(token, new()
        {
            ValidIssuer = metadata.Issuer, ValidAudience = settings.ClientId, IssuerSigningKeys = metadata.SigningKeys, ValidAlgorithms = Algorithms,
            RequireSignedTokens = true, RequireExpirationTime = true, ClockSkew = TimeSpan.FromMinutes(2),
        });
}
