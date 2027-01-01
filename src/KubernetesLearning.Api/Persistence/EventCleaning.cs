using System.Globalization;

namespace KubernetesLearning.Api.Persistence;

public static class EventCleaning
{
    private const int DefaultKeepDays = 90;
    private const string KeepSetting = "Session:KeepEventsDays";

    public static IServiceCollection AddEventCleanup(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton(new EventRetention(TimeSpan.FromDays(ReadKeepDays(configuration[KeepSetting]))));
        services.AddHostedService<EventCleanup>();
        return services;
    }

    private static int ReadKeepDays(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return DefaultKeepDays;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days is > 0 and <= 36500
            ? days
            : throw new InvalidOperationException($"Session__KeepEventsDays must be a whole number from 1 to 36500, not '{text}'.");
    }
}
