using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Notif.Api.Auth;
using Xunit;

namespace Notif.Tests.Auth;

/// <summary>
/// Unit/integration coverage for RS256 token validation in isolation: verifies JWKS signature checks,
/// required kid + subject claims, fail-closed JWKS unavailability, missing MetadataAddress startup error,
/// and the 30-second clock skew tolerance aligned with the gateway.
/// </summary>
public sealed class JwtBearerRs256Tests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync() => await StartAsync(healthy: true);

    public Task DisposeAsync()
    {
        _client.Dispose();
        return _app.DisposeAsync().AsTask();
    }

    [Fact]
    public async Task ValidRs256TokenFromJwks_IsAccepted()
    {
        var response = await GetProtectedAsync(Rs256Token());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Hs256Token_IsRejected()
    {
        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(48));
        var token = Sign(new SigningCredentials(key, SecurityAlgorithms.HmacSha256), kid: null);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetProtectedAsync(token)).StatusCode);
    }

    [Fact]
    public async Task Rs256TokenFromUnknownKey_IsRejected()
    {
        var foreign = new RsaSecurityKey(TestSigningKeys.Foreign) { KeyId = TestSigningKeys.Kid };
        var token = Sign(new SigningCredentials(foreign, SecurityAlgorithms.RsaSha256), TestSigningKeys.Kid);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetProtectedAsync(token)).StatusCode);
    }

    [Fact]
    public async Task Rs256TokenWithoutKid_IsRejected()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetProtectedAsync(Rs256Token(kid: null))).StatusCode);
    }

    [Fact]
    public async Task Rs256TokenWithin30SecondsClockSkew_IsAccepted()
    {
        var credentials = new SigningCredentials(
            new RsaSecurityKey(TestSigningKeys.Current) { KeyId = TestSigningKeys.Kid },
            SecurityAlgorithms.RsaSha256);
        var token = Sign(
            credentials,
            TestSigningKeys.Kid,
            notBefore: DateTime.UtcNow.AddMinutes(-10),
            expires: DateTime.UtcNow.AddSeconds(-15));

        Assert.Equal(HttpStatusCode.OK, (await GetProtectedAsync(token)).StatusCode);
    }

    [Fact]
    public async Task Rs256TokenBeyond30SecondsClockSkew_IsRejected()
    {
        var credentials = new SigningCredentials(
            new RsaSecurityKey(TestSigningKeys.Current) { KeyId = TestSigningKeys.Kid },
            SecurityAlgorithms.RsaSha256);
        var token = Sign(
            credentials,
            TestSigningKeys.Kid,
            notBefore: DateTime.UtcNow.AddMinutes(-10),
            expires: DateTime.UtcNow.AddSeconds(-45));

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetProtectedAsync(token)).StatusCode);
    }

    [Fact]
    public async Task ValidTokenWhileJwksUnavailable_IsRejected()
    {
        await _app.DisposeAsync();
        _client.Dispose();
        await StartAsync(healthy: false);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetProtectedAsync(Rs256Token())).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingMetadataAddress_FailsStartup(string? metadataAddress)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration["Jwt:MetadataAddress"] = metadataAddress;

        var ex = Assert.Throws<InvalidOperationException>(
            () => builder.Services.AddRs256JwtBearer(builder.Configuration));

        Assert.Contains("Jwt:MetadataAddress", ex.Message);
    }

    private async Task StartAsync(bool healthy)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration["Jwt:MetadataAddress"] = TestSigningKeys.MetadataAddress;
        builder.Services.AddRs256JwtBearer(builder.Configuration);
        builder.Services.AddAuthorization();
        var handler = new JwksStubHandler(healthy);
        builder.Services.PostConfigure<JwtBearerOptions>(
            JwtBearerDefaults.AuthenticationScheme,
            o => o.ConfigurationManager = handler.CreateConfigurationManager());

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapGet("/protected", () => Results.Ok()).RequireAuthorization();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private Task<HttpResponseMessage> GetProtectedAsync(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/protected");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private static string Rs256Token(string? kid = TestSigningKeys.Kid) =>
        Sign(
            new SigningCredentials(
                new RsaSecurityKey(TestSigningKeys.Current) { KeyId = kid },
                SecurityAlgorithms.RsaSha256),
            kid);

    private static string Sign(
        SigningCredentials credentials,
        string? kid,
        DateTime? notBefore = null,
        DateTime? expires = null)
    {
        var claims = new[] { new Claim(JwtRegisteredClaimNames.Sub, Guid.NewGuid().ToString()) };
        var header = new JwtHeader(credentials);
        if (kid is null)
        {
            header.Remove("kid");
        }

        var token = new JwtSecurityToken(
            header,
            new JwtPayload(
                "job-platform",
                "job-platform",
                claims,
                notBefore ?? DateTime.UtcNow.AddMinutes(-1),
                expires ?? DateTime.UtcNow.AddMinutes(10)));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
