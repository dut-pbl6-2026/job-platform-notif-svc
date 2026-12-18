using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Notif.Api.Auth;
using Notif.Api.Configuration;
using Notif.Api.Security;
using Notif.Tests.Auth;
using Xunit;

namespace Notif.Tests;

/// <summary>
/// Unit and pipeline tests for <see cref="StartupConfiguration.ValidateDevAuth"/> and
/// <see cref="DevAuthRegistration.UseDevAuthIfEnabled"/>.
/// </summary>
public sealed class StartupConfigurationTests
{
    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "Notif.Api";

        public string ContentRootPath { get; set; } = "";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value))
            .Build();

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void ValidateDevAuth_WhenEnabledOutsideDevelopment_Throws(string environment)
    {
        var cfg = Config((StartupConfiguration.DevAuthVariable, "true"));

        var ex = Assert.Throws<InvalidOperationException>(
            () => StartupConfiguration.ValidateDevAuth(cfg, new FakeEnvironment(environment)));

        Assert.Contains(StartupConfiguration.DevAuthVariable, ex.Message);
    }

    [Fact]
    public void ValidateDevAuth_WhenEnabledInDevelopment_DoesNotThrow()
    {
        var cfg = Config((StartupConfiguration.DevAuthVariable, "true"));

        StartupConfiguration.ValidateDevAuth(cfg, new FakeEnvironment(Environments.Development));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    public void ValidateDevAuth_WhenDisabledInProduction_DoesNotThrow(string? value)
    {
        var cfg = Config((StartupConfiguration.DevAuthVariable, value));

        StartupConfiguration.ValidateDevAuth(cfg, new FakeEnvironment(Environments.Production));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task Development_WithoutFlag_DoesNotTrustIdentityHeaders(string? flag)
    {
        await using var app = await StartWhoAmIHostAsync(Environments.Development, flag);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/whoami");
        request.Headers.Add(GatewayIdentityMiddleware.UserIdHeader, Guid.NewGuid().ToString());
        request.Headers.Add(GatewayIdentityMiddleware.RoleHeader, "Admin");

        using var response = await app.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Development_WithFlagTrue_TrustsHeadersWhenUnauthenticated()
    {
        var userId = Guid.NewGuid();
        await using var app = await StartWhoAmIHostAsync(Environments.Development, "true");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/whoami");
        request.Headers.Add(GatewayIdentityMiddleware.UserIdHeader, userId.ToString());
        request.Headers.Add(GatewayIdentityMiddleware.RoleHeader, "Admin");

        using var response = await app.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(userId.ToString(), body.GetProperty("id").GetString());
        Assert.Equal("Admin", body.GetProperty("role").GetString());
    }

    [Fact]
    public async Task Development_WithFlagTrue_JwtIdentityCannotBeOverriddenByHeaders()
    {
        var jwtUser = Guid.NewGuid();
        var spoofedUser = Guid.NewGuid();
        await using var app = await StartWhoAmIHostAsync(Environments.Development, "true");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/whoami");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestSigningKeys.CreateToken(jwtUser, "User"));
        request.Headers.Add(GatewayIdentityMiddleware.UserIdHeader, spoofedUser.ToString());
        request.Headers.Add(GatewayIdentityMiddleware.RoleHeader, "Admin");

        using var response = await app.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(jwtUser.ToString(), body.GetProperty("id").GetString());
        Assert.Equal("User", body.GetProperty("role").GetString());
    }

    private static async Task<WebApplication> StartWhoAmIHostAsync(string environment, string? devAuthFlag)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:MetadataAddress"] = TestSigningKeys.MetadataAddress,
            [StartupConfiguration.DevAuthVariable] = devAuthFlag,
        });
        builder.Services.AddRs256JwtBearer(builder.Configuration);
        builder.Services.AddAuthorization();
        var jwks = new JwksStubHandler(healthy: true);
        builder.Services.PostConfigure<JwtBearerOptions>(
            JwtBearerDefaults.AuthenticationScheme,
            o => o.ConfigurationManager = jwks.CreateConfigurationManager());

        var app = builder.Build();
        app.UseAuthentication();
        app.UseDevAuthIfEnabled();
        app.UseAuthorization();
        app.MapGet("/whoami", (HttpContext ctx) =>
        {
            var id = ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (id is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(new
            {
                id,
                role = ctx.User.FindFirst(ClaimTypes.Role)?.Value,
            });
        });
        await app.StartAsync();
        return app;
    }
}
