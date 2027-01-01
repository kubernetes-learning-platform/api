using KubernetesLearning.Api.Auth;
using KubernetesLearning.Api.Formatting;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Provisioning;
using KubernetesLearning.Api.Realtime;
using KubernetesLearning.Api.Security;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.SandboxClient;
using KubernetesLearning.Scenarios.Catalog;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

AppDomain.CurrentDomain.UnhandledException += (_, crash) =>
{
    Console.Error.WriteLine($"Unhandled exception. {crash.ExceptionObject}");
    Environment.Exit(1);
};

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Db");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("ConnectionStrings__Db is not set.");
}

builder.Services.AddSingleton(ScenarioCatalog.Load(Path.Combine(AppContext.BaseDirectory, "scenarios")));
builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddProtoJsonControllers();
builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("db");

builder.Services.AddSingleton(TimeProvider.System);
var sandboxMode = builder.Configuration["Sandbox:Mode"];
if (string.Equals(sandboxMode, "Fake", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddFakeProvisioner(builder.Configuration);
}
else if (string.Equals(sandboxMode, "Real", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddRabbitMqProvisioner(builder.Configuration);
}
else
{
    throw new InvalidOperationException($"Sandbox__Mode must be Fake or Real, not '{sandboxMode}'.");
}

builder.Services.AddSingleton<SessionBoot>();
builder.Services.AddScoped<SessionService>();
builder.Services.AddSandboxClient(builder.Configuration);
builder.Services.AddSingleton<EventStore>();
builder.Services.AddSingleton<QueuePositions>();
builder.Services.AddSingleton<SessionRegistry>();
builder.Services.AddIdleReaper(builder.Configuration);
builder.Services.AddEventCleanup(builder.Configuration);
builder.Services.AddDataProtection().SetApplicationName("kubelab-api").PersistKeysToDbContext<AppDbContext>();
builder.Services.AddSignIn(builder.Configuration, builder.Environment);
builder.Services.AddSignInRateLimit();
builder.Services.AddTrustedProxy(builder.Configuration);

await using var app = builder.Build();

var migrateOnly = args is ["migrate"];
if (migrateOnly || app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();
}

if (migrateOnly)
{
    return;
}

app.UseForwardedHeaders();
app.UseErrorBodies();
app.UseSameOriginRule();
app.UseRateLimiter();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20),
    KeepAliveTimeout = TimeSpan.FromSeconds(20),
});
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapSessionSocket();
app.MapHealthChecks("/healthz").AllowAnonymous();

await app.RunAsync();
