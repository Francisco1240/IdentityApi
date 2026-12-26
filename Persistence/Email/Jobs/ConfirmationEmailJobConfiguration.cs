using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Persistence.Identity;

namespace Persistence.Email.Jobs;

internal sealed class ConfirmationEmailJobConfiguration : IEntityTypeConfiguration<ConfirmationEmailJob>
{
    public void Configure(EntityTypeBuilder<ConfirmationEmailJob> builder)
    {
        builder.ToTable("ConfirmationEmailJobs", table =>
        {
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_Purpose", """
                "Purpose" BETWEEN 0 AND 10
                AND (("Purpose" BETWEEN 1 AND 3) = ("CredentialVersion" IS NOT NULL))
                AND ("CredentialVersion" IS NULL OR octet_length("CredentialVersion") = 32)
                AND (("Purpose" >= 2) = ("RelatedRequestId" IS NOT NULL))
                AND (("Purpose" >= 4) = ("ProtectedRecipient" IS NOT NULL))
                """);
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_Status", "\"Status\" IN (0, 1, 2, 3, 4)");
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_AttemptCount", "\"AttemptCount\" >= 0");
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_NextAttempt", "\"NextAttemptAtUtc\" >= \"CreatedAtUtc\"");
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_Expiry",
                "\"RegistrationExpiresAtUtc\" > \"CreatedAtUtc\"");
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_Completion",
                "(\"Status\" IN (0, 1)) = (\"CompletedAtUtc\" IS NULL)");
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_Reservation", """
                ("Status" = 1 AND "LockId" IS NOT NULL AND "LockedUntilUtc" IS NOT NULL)
                OR ("Status" <> 1 AND "LockId" IS NULL AND "LockedUntilUtc" IS NULL)
                """);
            table.HasCheckConstraint("CK_ConfirmationEmailJobs_Failure", """
                "FailureCode" IS NULL OR ("Status" = 3 AND "FailureCode" IN
                ('ConnectionFailed','AuthenticationFailed','TransientFailure','PermanentFailure','DeliveryUnknown'))
                """);
        });
        builder.Property(job => job.ExpiresAtUtc).HasColumnName("RegistrationExpiresAtUtc");
        builder.Property(job => job.Purpose).HasDefaultValue(Application.Abstractions.Email.EmailPurpose.Activation);
        builder.Property(job => job.FailureCode).HasMaxLength(32);
        builder.Property(job => job.AttemptCount).HasDefaultValue((short)0);
        builder.HasIndex(job => new { job.LockedUntilUtc, job.Id }).HasFilter("\"Status\" = 1");
        builder.HasKey(job => job.Id);
        builder.Property(job => job.Id).ValueGeneratedNever();
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(job => job.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(job => new { job.UserId, job.Purpose }).IsUnique()
            .HasDatabaseName("UX_ConfirmationEmailJobs_ActiveUser")
            .HasFilter("\"Status\" IN (0, 1) AND \"Purpose\" IN (0, 1)");
        builder.HasIndex(job => new { job.RelatedRequestId, job.Purpose }).IsUnique()
            .HasFilter("\"RelatedRequestId\" IS NOT NULL");
        builder.HasIndex(job => new { job.UserId, job.CreatedAtUtc });
        builder.HasIndex(job => new { job.NextAttemptAtUtc, job.CreatedAtUtc, job.Id })
            .HasDatabaseName("IX_ConfirmationEmailJobs_Pending").HasFilter("\"Status\" = 0");
        builder.HasIndex(job => job.CompletedAtUtc).HasFilter("\"CompletedAtUtc\" IS NOT NULL");
    }
}
