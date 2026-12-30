using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AuthCenter.Infrastructure.Persistence.Configurations;

public sealed class OrganizationConfiguration : IEntityTypeConfiguration<Organization>
{
    public void Configure(EntityTypeBuilder<Organization> builder)
    {
        builder.ToTable("Organizations");
        builder.HasKey(organization => organization.Id);
        builder.Property(organization => organization.Name).HasMaxLength(OrganizationNameRules.MaxLength).IsRequired();
        builder.Property(organization => organization.StatusReason).HasMaxLength(500);
        builder.Property(organization => organization.AcceptedTermsVersion).HasMaxLength(Organization.TermsVersionMaxLength).IsRequired();
        builder.HasIndex(organization => organization.Status);
    }
}

public sealed class OrganizationMemberConfiguration : IEntityTypeConfiguration<OrganizationMember>
{
    public void Configure(EntityTypeBuilder<OrganizationMember> builder)
    {
        builder.ToTable("OrganizationMembers");
        builder.HasKey(member => member.Id);
        builder.HasIndex(member => new { member.OrganizationId, member.UserId }).IsUnique();
        builder.HasIndex(member => member.UserId);
        builder.HasOne(member => member.Organization).WithMany(organization => organization.Members).HasForeignKey(member => member.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(member => member.User).WithMany().HasForeignKey(member => member.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class OrganizationDomainConfiguration : IEntityTypeConfiguration<OrganizationDomain>
{
    public void Configure(EntityTypeBuilder<OrganizationDomain> builder)
    {
        builder.ToTable("OrganizationDomains");
        builder.HasKey(domain => domain.Id);
        builder.Property(domain => domain.Name).HasMaxLength(DomainNames.MaxLength).IsRequired();
        builder.Property(domain => domain.Token).HasMaxLength(OrganizationDomain.TokenLength).IsRequired();
        builder.HasIndex(domain => new { domain.OrganizationId, domain.Name }).IsUnique();
        // For repeating the checks that are due.
        builder.HasIndex(domain => domain.NextCheckAt);
        builder.HasOne(domain => domain.Organization).WithMany().HasForeignKey(domain => domain.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class OrganizationInvitationConfiguration : IEntityTypeConfiguration<OrganizationInvitation>
{
    public void Configure(EntityTypeBuilder<OrganizationInvitation> builder)
    {
        builder.ToTable("OrganizationInvitations");
        builder.HasKey(invitation => invitation.Id);
        builder.Property(invitation => invitation.Email).HasMaxLength(OrganizationInvitation.EmailMaxLength);
        builder.Property(invitation => invitation.NormalizedEmail).HasMaxLength(OrganizationInvitation.EmailMaxLength);
        builder.Property(invitation => invitation.TokenHash).HasMaxLength(OrganizationInvitation.TokenHashLength).IsRequired();
        builder.HasIndex(invitation => invitation.TokenHash).IsUnique();
        // What the organization sees, and how many it sent today.
        builder.HasIndex(invitation => new { invitation.OrganizationId, invitation.CreatedAt });
        // Whether somebody who arrives at an application is invited to it.
        builder.HasIndex(invitation => new { invitation.ApplicationSystemId, invitation.NormalizedEmail });
        // For deleting the old ones.
        builder.HasIndex(invitation => invitation.ExpiresAt);
        builder.HasOne(invitation => invitation.Organization).WithMany().HasForeignKey(invitation => invitation.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(invitation => invitation.ApplicationSystem).WithMany().HasForeignKey(invitation => invitation.ApplicationSystemId).OnDelete(DeleteBehavior.Cascade);
        // SQL Server admits one path of cascades to a table, and the application already brings one that its
        // roles could repeat. People are anonymized, never deleted.
        builder.HasOne(invitation => invitation.Role).WithMany().HasForeignKey(invitation => invitation.RoleId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne(invitation => invitation.AcceptedBy).WithMany().HasForeignKey(invitation => invitation.AcceptedByUserId).OnDelete(DeleteBehavior.NoAction);
    }
}
