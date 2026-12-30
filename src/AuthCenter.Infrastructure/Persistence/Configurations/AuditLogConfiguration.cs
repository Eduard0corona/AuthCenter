using AuthCenter.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AuthCenter.Infrastructure.Persistence.Configurations;

public class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> builder)
    {
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Action).HasMaxLength(100).IsRequired();
        builder.Property(a => a.ApplicationCode).HasMaxLength(50);
        builder.Property(a => a.EntityName).HasMaxLength(100);
        builder.Property(a => a.EntityId).HasMaxLength(100);
        builder.Property(a => a.IpAddress).HasMaxLength(45);
        builder.Property(a => a.UserAgent).HasMaxLength(512);
        builder.Property(a => a.MetadataJson).HasColumnType("nvarchar(max)");
        builder.Property(a => a.TraceId).HasMaxLength(32).IsUnicode(false);
        builder.Property(a => a.CreatedAt).IsRequired();

        builder.HasIndex(a => a.CreatedAt).IsDescending();
        builder.HasIndex(a => a.UserId);
        // No foreign key: the audit trail outlives what it describes.
        builder.HasIndex(a => new { a.OrganizationId, a.CreatedAt });
        // For the activity of one application, with what tells which events are of it and shown, or each would be
        // looked up in the table. What belongs to no organization pays nothing for it.
        builder.HasIndex(a => new { a.OrganizationId, a.ApplicationCode, a.CreatedAt })
            .IncludeProperties(a => new { a.Action, a.EntityId }).HasFilter("[OrganizationId] IS NOT NULL");
        builder.HasIndex(a => a.Action);
        builder.HasIndex(a => a.TraceId).HasFilter("[TraceId] IS NOT NULL");
    }
}
