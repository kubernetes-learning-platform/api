using System.Globalization;

namespace KubernetesLearning.Api.Sessions;

public static class IdleReaping
{
    public static readonly TimeSpan DefaultMaxLifetime = TimeSpan.FromHours(3);

    private const int DefaultIdleMinutes = 30;
    private const string IdleSetting = "Session:IdleMinutes";
    private const string LifetimeSetting = "Session:MaxLifetime";

    public static IServiceCollection AddIdleReaper(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton(new SessionLimits(
            TimeSpan.FromMinutes(ReadIdleMinutes(configuration[IdleSetting])),
            ReadMaxLifetime(configuration[LifetimeSetting])));
        services.AddSingleton<SessionActivity>();
        services.AddHostedService<IdleReaper>();
        return services;
    }

    private static int ReadIdleMinutes(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return DefaultIdleMinutes;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes > 0
            ? minutes
            : throw new InvalidOperationException($"Session__IdleMinutes must be a whole number above 0, not '{text}'.");
    }

    private static TimeSpan ReadMaxLifetime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return DefaultMaxLifetime;
        }

        return TimeSpan.TryParseExact(text, "c", CultureInfo.InvariantCulture, out var lifetime) && lifetime > TimeSpan.Zero
            ? lifetime
            : throw new InvalidOperationException($"Session__MaxLifetime must be a time above zero such as 03:00:00, not '{text}'.");
    }
}
