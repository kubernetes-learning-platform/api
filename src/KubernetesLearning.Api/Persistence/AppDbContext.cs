using KubernetesLearning.Api.Persistence.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IDataProtectionKeyContext
{
    public const string OneActiveSessionIndex = "ux_sessions_one_active_per_user";

    public const int FailureMessageLength = 512;

    public DbSet<User> Users => Set<User>();

    public DbSet<UserLogin> UserLogins => Set<UserLogin>();

    public DbSet<Session> Sessions => Set<Session>();

    public DbSet<SessionEvent> SessionEvents => Set<SessionEvent>();

    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(user =>
        {
            user.ToTable("users");
            user.Property(u => u.Id).HasColumnName("id");
            user.Property(u => u.DisplayName).HasColumnName("display_name").HasMaxLength(User.MaxDisplayNameLength);
            user.Property(u => u.Email).HasColumnName("email").HasMaxLength(320);
            user.Property(u => u.CreatedAt).HasColumnName("created_at");
            user.HasIndex(u => u.Email).IsUnique();
        });

        modelBuilder.Entity<UserLogin>(login =>
        {
            login.ToTable("user_logins");
            login.HasKey(l => new { l.Provider, l.Subject });
            login.Property(l => l.Provider).HasColumnName("provider").HasMaxLength(32);
            login.Property(l => l.Subject).HasColumnName("subject").HasMaxLength(256);
            login.Property(l => l.UserId).HasColumnName("user_id");
            login.Property(l => l.CreatedAt).HasColumnName("created_at");
            login.HasOne<User>().WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Session>(session =>
        {
            session.ToTable("sessions");
            session.Property(s => s.Id).HasColumnName("id");
            session.Property(s => s.UserId).HasColumnName("user_id");
            session.Property(s => s.SandboxId).HasColumnName("sandbox_id").HasMaxLength(128);
            session.Property(s => s.SandboxHost).HasColumnName("sandbox_host").HasMaxLength(256);
            session.Property(s => s.ScenarioId).HasColumnName("scenario_id").HasMaxLength(128);
            session.Property(s => s.RepoUrl).HasColumnName("repo_url").HasMaxLength(2048);
            session.Property(s => s.Status).HasColumnName("status").HasMaxLength(16)
                .HasConversion(v => ToText(v), v => Enum.Parse<SessionState>(v, ignoreCase: true));
            session.Property(s => s.EndReason).HasColumnName("end_reason").HasMaxLength(16)
                .HasConversion(v => ToSnakeText(v!.Value), v => ParseEndReason(v));
            session.Property(s => s.FailureMessage).HasColumnName("failure_message").HasMaxLength(FailureMessageLength);
            session.Property(s => s.TokensUsed).HasColumnName("tokens_used");
            session.Property(s => s.CreatedAt).HasColumnName("created_at");
            session.Property(s => s.StartedAt).HasColumnName("started_at");
            session.Property(s => s.LastInputAt).HasColumnName("last_input_at");
            session.Property(s => s.EndedAt).HasColumnName("ended_at");

            session.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            session.HasIndex(s => new { s.UserId, s.CreatedAt });
            session.HasIndex(s => s.UserId)
                .HasDatabaseName(OneActiveSessionIndex)
                .IsUnique()
                .HasFilter("status IN ('queued', 'starting', 'live', 'reconnecting')");
        });

        modelBuilder.Entity<SessionEvent>(sessionEvent =>
        {
            sessionEvent.ToTable("session_events");
            sessionEvent.HasKey(e => new { e.SessionId, e.Seq });
            sessionEvent.Property(e => e.SessionId).HasColumnName("session_id");
            sessionEvent.Property(e => e.Seq).HasColumnName("seq").ValueGeneratedNever();
            sessionEvent.Property(e => e.At).HasColumnName("at");
            sessionEvent.Property(e => e.Kind).HasColumnName("kind").HasMaxLength(32);
            sessionEvent.Property(e => e.Payload).HasColumnName("payload");
            sessionEvent.HasOne<Session>().WithMany().HasForeignKey(e => e.SessionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DataProtectionKey>(key =>
        {
            key.ToTable("data_protection_keys");
            key.Property(k => k.Id).HasColumnName("id");
            key.Property(k => k.FriendlyName).HasColumnName("friendly_name");
            key.Property(k => k.Xml).HasColumnName("xml");
        });
    }

    private static string ToText(SessionState state) => state.ToString().ToLowerInvariant();

    private static string ToSnakeText(EndReason reason) => reason switch
    {
        EndReason.MaxLifetime => "max_lifetime",
        EndReason.StartOver => "start_over",
        _ => reason.ToString().ToLowerInvariant(),
    };

    private static EndReason ParseEndReason(string text) => Enum.Parse<EndReason>(text.Replace("_", "", StringComparison.Ordinal), ignoreCase: true);
}
