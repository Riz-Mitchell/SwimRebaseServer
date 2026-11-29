using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Sessions.Application.Services;
using Sessions.Domain.Models;

namespace Sessions.Infrastructure.Configurations;

public sealed class ParachuteSizeConfiguration : IEntityTypeConfiguration<ParachuteSize>
{
    public void Configure(EntityTypeBuilder<ParachuteSize> builder)
    {
        builder.ToTable("parachute_sizes");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.OwnerId).IsRequired();
        builder.Property(s => s.Name).IsRequired().HasMaxLength(ParachuteSizeService.MaxNameLength);
        builder.Property(s => s.NormalizedName).IsRequired().HasMaxLength(ParachuteSizeService.MaxNameLength);
        builder.Property(s => s.WidthCm).HasPrecision(8, 2);
        builder.Property(s => s.HeightCm).HasPrecision(8, 2);
        builder.HasIndex(s => new { s.OwnerId, s.NormalizedName }).IsUnique();
    }
}
