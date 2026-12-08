using KubernetesLearning.Api.Persistence.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Persistence;

/// <summary>
/// The api's Postgres database. Tables are added with the features that need them.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<User> Users => Set<User>();

    /// <summary>The keys that encrypt the sign-in cookie, kept here so a restart doesn't sign everyone out.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(user =>
        {
            user.ToTable("users");
            user.Property(u => u.Id).HasColumnName("id");
            user.Property(u => u.DisplayName).HasColumnName("display_name").HasMaxLength(40);
            user.Property(u => u.AuthProvider).HasColumnName("auth_provider").HasMaxLength(32);
            user.Property(u => u.AuthSubject).HasColumnName("auth_subject").HasMaxLength(256);
            user.Property(u => u.CreatedAt).HasColumnName("created_at");
            user.HasIndex(u => new { u.AuthProvider, u.AuthSubject }).IsUnique();
        });

        modelBuilder.Entity<DataProtectionKey>(key =>
        {
            key.ToTable("data_protection_keys");
            key.Property(k => k.Id).HasColumnName("id");
            key.Property(k => k.FriendlyName).HasColumnName("friendly_name");
            key.Property(k => k.Xml).HasColumnName("xml");
        });
    }
}
