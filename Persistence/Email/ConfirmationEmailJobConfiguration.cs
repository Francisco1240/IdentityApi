using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Persistence.Identity;

namespace Persistence.Email;

internal sealed class ConfirmationEmailJobConfiguration : IEntityTypeConfiguration<ConfirmationEmailJob>
{
    public void Configure(EntityTypeBuilder<ConfirmationEmailJob> builder)
    {
        builder.ToTable("ConfirmationEmailJobs", table =>
        {
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_Status", "\"Status\" IN (0, 1, 2, 3, 4)");
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_Expiry",
                "\"RegistrationExpiresAtUtc\" > \"CreatedAtUtc\"");
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_Completion",
                "(\"Status\" IN (0, 1)) = (\"CompletedAtUtc\" IS NULL)");
        });
        builder.HasKey(job => job.Id);
        builder.Property(job => job.Id).ValueGeneratedNever();
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(job => job.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(job => job.UserId).IsUnique()
            .HasDatabaseName("UX_ConfirmationEmailJobs_ActiveUser")
            .HasFilter("\"Status\" IN (0, 1)");
        builder.HasIndex(job => new { job.UserId, job.CreatedAtUtc });
        builder.HasIndex(job => new { job.CreatedAtUtc, job.Id }).HasFilter("\"Status\" = 0");
    }
}
