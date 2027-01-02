using AuthCenter.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AuthCenter.Infrastructure.Persistence.Configurations;

public sealed class OrganizationSignOnConfiguration : IEntityTypeConfiguration<OrganizationSignOn>
{
    public void Configure(EntityTypeBuilder<OrganizationSignOn> builder)
    {
        builder.ToTable("OrganizationSignOns");
        builder.HasKey(signOn => signOn.OrganizationId);
        builder.HasOne<Organization>().WithOne().HasForeignKey<OrganizationSignOn>(signOn => signOn.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class OrganizationSignOnConnectionConfiguration : IEntityTypeConfiguration<OrganizationSignOnConnection>
{
    public void Configure(EntityTypeBuilder<OrganizationSignOnConnection> builder)
    {
        builder.ToTable("OrganizationSignOnConnections");
        builder.HasKey(connection => connection.Id);
        // As in FederationProviders.
        builder.Property(connection => connection.Protocol).HasConversion<string>().HasMaxLength(20);
        builder.Property(connection => connection.Issuer).HasMaxLength(500).IsRequired();
        builder.Property(connection => connection.ClientId).HasMaxLength(300);
        builder.Property(connection => connection.ProtectedClientSecret).HasMaxLength(4000);
        builder.Property(connection => connection.SamlSingleSignOnUrl).HasMaxLength(1000);
        builder.Property(connection => connection.SamlSigningCertificatePem).HasMaxLength(10000);
        builder.Property(connection => connection.TestedEmail).HasMaxLength(256);
        // The one that works and the one being prepared.
        builder.HasIndex(connection => new { connection.OrganizationId, connection.IsLive }).IsUnique();
        builder.HasOne<Organization>().WithMany().HasForeignKey(connection => connection.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}
