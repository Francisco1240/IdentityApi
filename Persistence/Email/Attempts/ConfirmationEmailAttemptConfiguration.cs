using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Persistence.Email.Attempts;

internal sealed class ConfirmationEmailAttemptConfiguration : IEntityTypeConfiguration<ConfirmationEmailAttempt>
{
    public void Configure(EntityTypeBuilder<ConfirmationEmailAttempt> builder)
    {
        builder.ToTable("ConfirmationEmailAttempts", table =>
        {
            table.HasCheckConstraint("CK_ConfirmationEmailAttempts_RecipientKey", "octet_length(\"RecipientKey\") = 32");
            table.HasCheckConstraint("CK_ConfirmationEmailAttempts_Purpose", "\"Purpose\" BETWEEN 0 AND 10");
            // Ineligible registrations never reach the transport.
            table.HasCheckConstraint("CK_ConfirmationEmailAttempts_Outcome", "\"Outcome\" IN (0, 1, 3, 4, 5, 6)");
            table.HasCheckConstraint("CK_ConfirmationEmailAttempts_Completion", """
                ("Outcome" IS NULL) = ("CompletedAtUtc" IS NULL)
                AND ("CompletedAtUtc" IS NULL OR "CompletedAtUtc" >= "StartedAtUtc")
                """);
        });
        builder.Property(a => a.Purpose).HasDefaultValue(Application.Abstractions.Email.EmailPurpose.Activation);
        builder.HasKey(attempt => attempt.Id);
        builder.Property(attempt => attempt.Id).ValueGeneratedNever();
        builder.Property(attempt => attempt.Outcome).HasConversion<short>();
        builder.HasIndex(attempt => new { attempt.RecipientKey, attempt.StartedAtUtc });
        builder.HasIndex(attempt => attempt.StartedAtUtc);
        builder.HasIndex(attempt => new { attempt.JobId, attempt.StartedAtUtc });
    }
}
