using DBPilot.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DBPilot.Infrastructure.Persistence;

/// <summary>
/// Local SQLite store for everything DBPilot needs to remember between sessions:
/// connections, SQL history, favorites, workspace/layout state, projects and preferences.
/// </summary>
public class DBPilotDbContext(DbContextOptions<DBPilotDbContext> options) : DbContext(options)
{
    public DbSet<DatabaseConnection> Connections => Set<DatabaseConnection>();
    public DbSet<QueryHistoryEntry> HistoryEntries => Set<QueryHistoryEntry>();
    public DbSet<FavoriteQuery> FavoriteQueries => Set<FavoriteQuery>();
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<UserSettings> UserSettings => Set<UserSettings>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<QueryDocument> QueryDocuments => Set<QueryDocument>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DatabaseConnection>(builder =>
        {
            builder.HasKey(c => c.Id);
            builder.Property(c => c.AdditionalParameters).HasConversion(JsonValueConverters.StringDictionary);
        });

        modelBuilder.Entity<QueryHistoryEntry>().HasKey(h => h.Id);

        modelBuilder.Entity<FavoriteQuery>().HasKey(f => f.Id);

        modelBuilder.Entity<Workspace>(builder =>
        {
            builder.HasKey(w => w.Id);
            builder.Property(w => w.OpenDocumentIds).HasConversion(JsonValueConverters.GuidList);
            builder.Property(w => w.ActiveConnectionIds).HasConversion(JsonValueConverters.GuidList);
        });

        modelBuilder.Entity<UserSettings>(builder =>
        {
            builder.HasKey(s => s.Id);
            builder.Property(s => s.Preferences).HasConversion(JsonValueConverters.StringDictionary);
        });

        modelBuilder.Entity<Project>(builder =>
        {
            builder.HasKey(p => p.Id);
            builder.Property(p => p.ConnectionIds).HasConversion(JsonValueConverters.GuidList);
            builder.HasMany(p => p.Documents).WithOne().OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<QueryDocument>(builder =>
        {
            builder.HasKey(d => d.Id);
            builder.HasOne(d => d.Connection).WithMany().OnDelete(DeleteBehavior.SetNull);
        });
    }
}
