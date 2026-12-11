
using Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Persistence.Constant;

namespace Persistence.Configuration
{
    internal sealed class PersonConfiguration : IEntityTypeConfiguration<Person>
    {
        public void Configure(EntityTypeBuilder<Person> builder)
        {
            // Table name
            builder.ToTable(TableNames.Person);
            // Primary key
            builder.HasKey(p => p.Id);
            builder.Property(p => p.Id).ValueGeneratedNever();

            // Required properties with maximum lengths
            builder.Property(p => p.Name)
                .IsRequired()
                .HasMaxLength(100);
            builder.Property(p => p.LastName)
                .IsRequired()
                .HasMaxLength(100);
            builder.Property(p => p.CountryId).IsRequired();
            // Relationship with Country (many people can belong to one country)
            builder.HasOne(p => p.Country)
                .WithMany() // Country has no collection of people
                .HasForeignKey(p => p.CountryId)
                .OnDelete(DeleteBehavior.Restrict);
            // Record date
            builder.Property(p => p.RecordDate)
                .IsRequired()
                .HasColumnType("timestamp with time zone");
        }
    }
}
