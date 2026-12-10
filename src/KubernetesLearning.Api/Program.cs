using KubernetesLearning.Api.Auth;
using KubernetesLearning.Api.Formatting;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Provisioning;
using KubernetesLearning.Api.Realtime;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.SandboxClient;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Db");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("ConnectionStrings__Db is not set.");
}

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddProtoJsonControllers();
builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("db");

var sandboxMode = builder.Configuration["Sandbox:Mode"];
if (!string.Equals(sandboxMode, "Fake", StringComparison.OrdinalIgnoreCase))
{
    // Real mode, through RabbitMQ to envmgr, comes in Milestone 2.
    throw new InvalidOperationException($"Sandbox__Mode must be Fake for now, not '{sandboxMode}'.");
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IAuthProvider, NameOnlyAuthProvider>();
builder.Services.AddSingleton<FakeProvisioner>();
builder.Services.AddSingleton<ISandboxProvisioner>(services => services.GetRequiredService<FakeProvisioner>());
builder.Services.AddHostedService(services => services.GetRequiredService<FakeProvisioner>());
builder.Services.AddScoped<SessionService>();
builder.Services.AddSandboxClient(builder.Configuration);
builder.Services.AddSingleton<SessionRegistry>();
builder.Services.AddDataProtection().SetApplicationName("kubelab-api").PersistKeysToDbContext<AppDbContext>();
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "kubelab_auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        // Local dev runs on plain HTTP; everywhere else the cookie only travels over HTTPS.
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;
        // An API answers 401 and 403 instead of redirecting to a login page.
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();
}

app.UseErrorBodies();
app.UseWebSockets(new WebSocketOptions
{
    // Pings find a browser that vanished without closing, so its socket doesn't hold a LiveSession's queue.
    KeepAliveInterval = TimeSpan.FromSeconds(20),
    KeepAliveTimeout = TimeSpan.FromSeconds(20),
});
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapSessionSocket();
app.MapHealthChecks("/healthz");

await app.RunAsync();
