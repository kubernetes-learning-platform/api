namespace KubernetesLearning.Api.Provisioning;

public static class RabbitMqProvisioning
{
    private const string UrlSetting = "RabbitMq:Url";

    public static IServiceCollection AddRabbitMqProvisioner(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!Uri.TryCreate(configuration[UrlSetting], UriKind.Absolute, out var url) || url.Scheme is not ("amqp" or "amqps"))
        {
            throw new InvalidOperationException("Sandbox__Mode=Real needs RabbitMq__Url, an amqp:// or amqps:// address.");
        }

        services.AddSingleton(new WorkQueueSettings(url));
        services.AddSingleton<WorkQueueClient>();
        services.AddSingleton<RabbitMqProvisioner>();
        services.AddSingleton<ISandboxProvisioner>(provider => provider.GetRequiredService<RabbitMqProvisioner>());
        services.AddHostedService(provider => provider.GetRequiredService<RabbitMqProvisioner>());
        return services;
    }
}
