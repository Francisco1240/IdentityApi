using Microsoft.EntityFrameworkCore;

using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Persistence.Identity;

namespace Persistence
{
    public sealed class ApplicationDbContext : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>
    {
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options,
            ILogger<ApplicationDbContext> logger) : base(options)
        {
            // Covers both SaveChanges and SaveChangesAsync. Never pass the exception to a sink.
            SaveChangesFailed += (_, args) =>
            {
                // Concurrency conflicts have a separate EF diagnostic and are handled by Identity.
                if (args.Exception is DbUpdateConcurrencyException)
                    return;

                var cause = args.Exception.GetBaseException();
                logger.LogError(CoreEventId.SaveChangesFailed,
                    "Persistence write failed ({ExceptionType}, SQLSTATE {SqlState}).",
                    cause.GetType().Name, (cause as PostgresException)?.SqlState);
            };
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);
            // The default event carries both the exception and a formatted copy of its contents.
            optionsBuilder.ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.SaveChangesFailed));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.UseOpenIddict<Guid>();
            modelBuilder.Entity<UserSession>(s =>
            {
                s.ToTable("UserSessions");
                s.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.UserId);
                s.HasIndex(e => new { e.UserId, e.RevokedAtUtc });
                s.HasIndex(e => e.ExpiresAtUtc);
                s.Property(e => e.AuthenticationMethod).HasMaxLength(8);
                s.Property(e => e.RevocationReason).HasMaxLength(64);
            });
            modelBuilder.Entity<PendingEmailChange>(p =>
            {
                p.ToTable("PendingEmailChanges");
                p.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.UserId);
                p.HasIndex(e => e.UserId).IsUnique();
                p.HasIndex(e => e.ExpiresAtUtc);
            });
            modelBuilder.Entity<SecurityAuditEvent>(audit =>
            {
                audit.ToTable("SecurityAuditEvents");
                audit.HasIndex(e => e.OccurredAtUtc);
                audit.HasIndex(e => new { e.OccurredAtUtc, e.Id }).HasFilter("\"PendingNotification\" IS NOT NULL");
                audit.HasIndex(e => new { e.UserId, e.Action, e.OccurredAtUtc });
                audit.Property(e => e.Action).HasMaxLength(64);
                audit.Property(e => e.Client).HasMaxLength(128);
                audit.Property(e => e.TraceId).HasMaxLength(32);
            });
            modelBuilder.ApplyConfigurationsFromAssembly(AssemblyReference.Assembly);
        }
    }
}
