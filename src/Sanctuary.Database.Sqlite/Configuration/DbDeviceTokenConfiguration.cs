using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

using Sanctuary.Database.Entities;

namespace Sanctuary.Database.Sqlite.Configuration;

public sealed class DbDeviceTokenConfiguration : IEntityTypeConfiguration<DbDeviceToken>
{
    public void Configure(EntityTypeBuilder<DbDeviceToken> builder)
    {
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).IsRequired().ValueGeneratedOnAdd();

        // The lookup that authenticates a token is by this index, never by comparing secrets in code.
        builder.HasIndex(t => t.TokenHash).IsUnique();
        builder.Property(t => t.TokenHash).IsRequired().HasMaxLength(32).IsFixedLength();

        builder.HasIndex(t => t.FamilyId);
        builder.Property(t => t.FamilyId).IsRequired();

        builder.Property(t => t.Kind).IsRequired();

        builder.Property(t => t.Created).IsRequired();
        builder.Property(t => t.LastUsed).IsRequired(false);
        builder.Property(t => t.IdleExpires).IsRequired();
        builder.Property(t => t.AbsoluteExpires).IsRequired();
        builder.Property(t => t.RevokedAt).IsRequired(false);

        // No foreign key on purpose (see DbDeviceToken.ReplacedById).
        builder.Property(t => t.ReplacedById).IsRequired(false);

        builder.Property(t => t.Label).IsRequired(false).HasMaxLength(40);

        builder.HasOne(t => t.User)
            .WithMany()
            .HasForeignKey(t => t.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
