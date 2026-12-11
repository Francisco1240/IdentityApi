
using Domain.Entities;
using Persistence.Constant;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Persistence.Configuration
{
    internal sealed class CountryConfiguration : IEntityTypeConfiguration<Country>
    {
        public void Configure(EntityTypeBuilder<Country> builder)
        {
            builder.ToTable(TableNames.Country);
            builder.HasKey(c => c.Id);
            // The use case supplies the Id.
            builder.Property(c => c.Id)
                   .ValueGeneratedNever();
            builder.Property(c => c.Name)
               .IsRequired()
               .HasMaxLength(100);
        }
    }
}
