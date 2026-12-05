using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Notif.Tests.Auth;

/// <summary>RSA keys generated per test process. Nothing is committed.</summary>
public static class TestSigningKeys
{
    public const string Kid = "test-kid";
    public const string MetadataAddress = "http://auth.test/.well-known/openid-configuration";
    public const string JwksAddress = "http://auth.test/.well-known/jwks.json";

    /// <summary>The key auth-svc would sign with. Published in the stub JWKS.</summary>
    public static RSA Current { get; } = RSA.Create(2048);

    /// <summary>A key nobody publishes. Tokens from it must be rejected.</summary>
    public static RSA Foreign { get; } = RSA.Create(2048);

    public static string JwksJson { get; } = BuildJwks(Current);

    /// <summary>Mints an RS256 access token matching auth-svc's claim contract.</summary>
    public static string CreateToken(Guid userId, string? role = "User")
    {
        var key = new RsaSecurityKey(Current) { KeyId = Kid };
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new(ClaimTypes.NameIdentifier, userId.ToString()),
        };
        if (!string.IsNullOrWhiteSpace(role))
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var token = new JwtSecurityToken(
            issuer: "job-platform",
            audience: "job-platform",
            claims: claims,
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string BuildJwks(RSA rsa)
    {
        var p = rsa.ExportParameters(includePrivateParameters: false);
        return JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new { kty = "RSA", use = "sig", alg = "RS256", kid = Kid, n = Base64Url(p.Modulus!), e = Base64Url(p.Exponent!) },
            },
        });
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Stands in for auth-svc on the validator's backchannel: serves discovery and JWKS. A failing instance
/// answers 503 to everything, which must make the service refuse every token.
/// </summary>
public sealed class JwksStubHandler(bool healthy) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!healthy)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }

        var body = request.RequestUri?.AbsolutePath switch
        {
            "/.well-known/openid-configuration" => JsonSerializer.Serialize(new { issuer = "job-platform", jwks_uri = TestSigningKeys.JwksAddress }),
            "/.well-known/jwks.json" => TestSigningKeys.JwksJson,
            _ => null,
        };
        if (body is null)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
    }

    /// <summary>Configuration manager that fetches through this stub, as the validator fetches from auth-svc.</summary>
    public ConfigurationManager<OpenIdConnectConfiguration> CreateConfigurationManager() =>
        new(
            TestSigningKeys.MetadataAddress,
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever(new HttpClient(this)) { RequireHttps = false });
}
