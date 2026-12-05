using System.Security.Claims;
using Notif.Api.Configuration;

namespace Notif.Api.Security;

/// <summary>
/// Local-development identity shortcut, registered only when <c>DEV_AUTH_ENABLED=true</c> in the
/// <c>Development</c> environment (see <c>Program.cs</c>). Builds <see cref="HttpContext.User"/> from
/// <c>X-User-Id</c>/<c>X-User-Role</c> only when the request was not already authenticated by a JWT.
/// Outside <c>Development</c>, enabling <c>DEV_AUTH_ENABLED</c> fails startup and unflagged instances
/// ignore caller-supplied headers completely.
/// </summary>
public sealed class GatewayIdentityMiddleware
{
    public const string UserIdHeader = "X-User-Id";
    public const string RoleHeader = "X-User-Role";

    private readonly RequestDelegate _next;
    private readonly bool _enabled;

    public GatewayIdentityMiddleware(
        RequestDelegate next,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        StartupConfiguration.ValidateDevAuth(configuration, environment);
        _next = next;
        _enabled = environment.IsDevelopment() && StartupConfiguration.IsDevAuthEnabled(configuration);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (_enabled && context.User.Identity?.IsAuthenticated != true)
        {
            var userId = context.Request.Headers[UserIdHeader].FirstOrDefault();
            var role = context.Request.Headers[RoleHeader].FirstOrDefault();

            if (Guid.TryParse(userId, out var id))
            {
                var claims = new List<Claim>
                {
                    new(ClaimTypes.NameIdentifier, id.ToString()),
                };

                if (!string.IsNullOrWhiteSpace(role))
                {
                    claims.Add(new Claim(ClaimTypes.Role, role.Trim()));
                }

                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "DevHeader"));
            }
        }

        await _next(context);
    }
}

/// <summary>Pipeline registration for the opt-in development header auth.</summary>
public static class DevAuthRegistration
{
    /// <summary>
    /// Validates <c>DEV_AUTH_ENABLED</c> and registers <see cref="GatewayIdentityMiddleware"/> only in
    /// <c>Development</c> when <c>DEV_AUTH_ENABLED=true</c>.
    /// </summary>
    public static IApplicationBuilder UseDevAuthIfEnabled(this IApplicationBuilder app)
    {
        var environment = app.ApplicationServices.GetRequiredService<IHostEnvironment>();
        var configuration = app.ApplicationServices.GetRequiredService<IConfiguration>();
        StartupConfiguration.ValidateDevAuth(configuration, environment);

        if (environment.IsDevelopment() && StartupConfiguration.IsDevAuthEnabled(configuration))
        {
            var logger = app.ApplicationServices
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger<GatewayIdentityMiddleware>();
            logger.LogWarning(
                "GatewayIdentityMiddleware enabled: trusting {UserIdHeader}/{RoleHeader} headers ({DevAuthVariable}=true, Development only).",
                GatewayIdentityMiddleware.UserIdHeader,
                GatewayIdentityMiddleware.RoleHeader,
                StartupConfiguration.DevAuthVariable);
            app.UseMiddleware<GatewayIdentityMiddleware>();
        }

        return app;
    }
}
