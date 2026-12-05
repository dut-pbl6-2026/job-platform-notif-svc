using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Notif.Api.Endpoints;
using Notif.Api.Security;
using Notif.Core.Entities;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Data;
using Notif.Infrastructure.Services;
using Xunit;

namespace Notif.Tests;

/// <summary>
/// Regression tests for notification history authentication hardening:
/// caller-supplied <c>X-User-*</c> headers must never grant identity in Production, and
/// enabling <c>DEV_AUTH_ENABLED</c> outside Development must fail startup immediately.
/// </summary>
public sealed class NotificationAuthSecurityTests
{
    private const string HistoryToken = "hist_test-Token_456";
    private const string DevAuthSetting = "DEV_AUTH_ENABLED";

    private static async Task<WebApplication> StartProductionHostAsync(string? devAuthEnabled = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [NotificationHistoryEndpoint.TokenSetting] = HistoryToken,
            [DevAuthSetting] = devAuthEnabled,
        });

        var dbName = "NotifAuthSec_" + Guid.NewGuid();
        builder.Services.AddDbContext<NotifDbContext>(o => o.UseInMemoryDatabase(dbName));
        builder.Services.AddSingleton(TelegramOptions.Disabled);
        builder.Services.AddSingleton<ITelegramSender>(new FakeTelegramSender());
        builder.Services.AddScoped<TelegramUpdateHandler>();
        builder.Services.AddSingleton<IUserEmailLookup>(new FakeUserEmailLookup());

        var app = builder.Build();
        app.UseMiddleware<GatewayIdentityMiddleware>();
        app.MapNotificationEndpoints();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task History_InProduction_WithIdentityHeadersAndNoToken_Returns401()
    {
        await using var app = await StartProductionHostAsync();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NotifDbContext>();
            db.NotificationLogs.Add(new NotificationLog(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "application.submitted",
                "",
                "alice@example.com",
                "New application",
                "application-submitted"));
            await db.SaveChangesAsync();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/notifications/history?page=1&size=20");
        request.Headers.TryAddWithoutValidation(GatewayIdentityMiddleware.UserIdHeader, Guid.NewGuid().ToString());
        request.Headers.TryAddWithoutValidation(GatewayIdentityMiddleware.RoleHeader, "Admin");

        using var response = await app.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("alice@example.com", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Startup_InProduction_WithDevAuthEnabled_ThrowsInvalidOperationException()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var app = await StartProductionHostAsync(devAuthEnabled: "true");
        });
    }
}
