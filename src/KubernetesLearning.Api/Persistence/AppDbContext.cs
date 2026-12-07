using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Persistence;

/// <summary>
/// The api's Postgres database. Tables are added with the features that need them.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options);
