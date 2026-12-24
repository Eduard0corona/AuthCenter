using AuthCenter.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AuthCenter.Infrastructure.Persistence.Configurations;

public class UserApprovalDeviceConfiguration : IEntityTypeConfiguration<UserApprovalDevice>
{
    public void Configure(EntityTypeBuilder<UserApprovalDevice> builder)
    {
        builder.HasKey(d => d.Id);
        builder.HasIndex(d => d.TokenHash).IsUnique();
        builder.HasIndex(d => d.UserId);
        builder.Property(d => d.Name).HasMaxLength(100).IsRequired();
        builder.Property(d => d.TokenHash).HasMaxLength(128).IsRequired();
        builder.Property(d => d.PushEndpoint).HasMaxLength(2048);
        builder.Property(d => d.PushP256dh).HasMaxLength(128);
        builder.Property(d => d.PushAuth).HasMaxLength(64);

        builder.HasOne(d => d.User)
            .WithMany()
            .HasForeignKey(d => d.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
