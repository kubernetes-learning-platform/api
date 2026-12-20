using System.Globalization;

namespace KubernetesLearning.Api.Provisioning;

public static class FakeProvisioning
{
    private const string CapacitySetting = "Sandbox:FakeCapacity";

    public static IServiceCollection AddFakeProvisioner(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton(new FakeQueueSettings(ReadCapacity(configuration[CapacitySetting])));
        services.AddSingleton<FakeProvisioner>();
        services.AddSingleton<ISandboxProvisioner>(provider => provider.GetRequiredService<FakeProvisioner>());
        services.AddHostedService(provider => provider.GetRequiredService<FakeProvisioner>());
        return services;
    }

    private static int? ReadCapacity(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var capacity) && capacity > 0
            ? capacity
            : throw new InvalidOperationException($"Sandbox__FakeCapacity must be a whole number above 0, not '{text}'.");
    }
}
