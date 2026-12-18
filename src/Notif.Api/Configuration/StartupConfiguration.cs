using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Notif.Api.Configuration;

/// <summary>
/// Startup policy checks for security-sensitive configuration settings.
/// </summary>
public static class StartupConfiguration
{
    public const string DevAuthVariable = "DEV_AUTH_ENABLED";

    public static bool IsDevAuthEnabled(IConfiguration configuration) =>
        string.Equals(configuration[DevAuthVariable]?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>DEV_AUTH_ENABLED is a local-only opt-in: refuse it outside the Development environment.</summary>
    public static void ValidateDevAuth(IConfiguration configuration, IHostEnvironment environment)
    {
        if (IsDevAuthEnabled(configuration) && !environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                $"{DevAuthVariable} is only allowed in the Development environment.");
        }
    }
}
