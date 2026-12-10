using Microsoft.EntityFrameworkCore;
using NextTrain.Core.Domain;

namespace NextTrain.Api.Data
{
    /// <summary>
    /// The database, as EF Core sees it: each DbSet below is a table, and OnModelCreating spells out keys,
    /// indexes, and column sizes. After changing an entity or this file, add a migration
    /// (dotnet ef migrations add <Name> --project NextTrain.Api); the API applies pending migrations at startup.
    /// </summary>
    public class NextTrainDbContext : DbContext
    {
        public NextTrainDbContext(DbContextOptions<NextTrainDbContext> options)
            : base(options)
        {
        }

        // DbSets = tables (named after the property: "Stations", "UserCommutes"; "Id" is each one's key).
        public DbSet<Station> Stations { get; set; } = null!;
        public DbSet<UserCommute> UserCommutes { get; set; } = null!;
        public DbSet<PushDevice> PushDevices { get; set; } = null!;
        public DbSet<SentNotification> SentNotifications { get; set; } = null!;
        public DbSet<LiveActivityToken> LiveActivityTokens { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Station>(entity =>
            {
                entity.HasIndex(s => s.MbtaStopId).IsUnique();
                entity.Property(s => s.MbtaStopId).IsRequired().HasMaxLength(50);
                entity.Property(s => s.Name).IsRequired().HasMaxLength(200);
                entity.Property(s => s.RouteId).HasMaxLength(50);
                entity.Property(s => s.BusRoutes).HasMaxLength(1000); // the busiest busways have ~15 routes
                entity.Property(s => s.Landmark).HasMaxLength(60); // build.mjs keeps names to 40 characters
            });

            modelBuilder.Entity<UserCommute>(entity =>
            {
                entity.HasIndex(uc => uc.UserId);
                entity.Property(uc => uc.UserId).IsRequired().HasMaxLength(100);
                entity.Property(uc => uc.RouteId).IsRequired().HasMaxLength(50);
                entity.Property(uc => uc.ActiveDays).IsRequired().HasMaxLength(50);
                entity.Property(uc => uc.Label).HasMaxLength(30);
                // Existing rows get true, so they keep their alerts. Sentinel true: EF leaves the column to that
                // default when Alerts is true, and still writes an explicit false.
                entity.Property(uc => uc.Alerts).HasDefaultValue(true).HasSentinel(true);
                entity.HasOne(uc => uc.Station)
                      .WithMany()
                      .HasForeignKey(uc => uc.StationId)
                      .OnDelete(DeleteBehavior.Restrict);
                entity.Property(uc => uc.TransferRouteId).HasMaxLength(50);
                entity.HasOne(uc => uc.TransferStation)
                      .WithMany()
                      .HasForeignKey(uc => uc.TransferStationId)
                      .OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(uc => uc.TransferFromStation)
                      .WithMany()
                      .HasForeignKey(uc => uc.TransferFromStationId)
                      .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<PushDevice>(entity =>
            {
                entity.HasIndex(d => d.Token).IsUnique();
                entity.HasIndex(d => d.UserId).IsUnique();
                entity.Property(d => d.UserId).IsRequired().HasMaxLength(100);
                entity.Property(d => d.Token).IsRequired().HasMaxLength(200);
            });

            modelBuilder.Entity<LiveActivityToken>(entity =>
            {
                entity.HasIndex(t => t.UserId).IsUnique();
                entity.HasIndex(t => t.Token).IsUnique();
                entity.Property(t => t.UserId).IsRequired().HasMaxLength(100);
                entity.Property(t => t.Token).IsRequired().HasMaxLength(400);
            });

            modelBuilder.Entity<SentNotification>(entity =>
            {
                entity.HasIndex(n => new { n.UserId, n.AlertId }).IsUnique();
                entity.HasIndex(n => n.SentAtUtc);
                entity.Property(n => n.UserId).IsRequired().HasMaxLength(100);
                entity.Property(n => n.AlertId).IsRequired().HasMaxLength(50);
            });
        }
    }
}
