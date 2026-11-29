using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Data;

public partial class CmsDbContext
{
    public DbSet<PromoCodeEntity> PromoCodes => Set<PromoCodeEntity>();
    public DbSet<PromoRedemptionEntity> PromoRedemptions => Set<PromoRedemptionEntity>();

    private static void ConfigurePromo(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PromoCodeEntity>(entity =>
        {
            entity.ToTable("PromoCodes");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.Code).HasMaxLength(PromoCodeEntity.MaxCodeLength).IsRequired();
            entity.Property(e => e.Kind).HasMaxLength(16).IsRequired();
            entity.Property(e => e.Value).HasColumnType("decimal(10,2)");
            entity.Property(e => e.Note).HasMaxLength(200);
            entity.Property(e => e.CreatedBy).HasMaxLength(64);
            // The code is unique (stored in upper case)
            entity.HasIndex(e => e.Code).IsUnique();
            // ZoneId is a plain id: a zone can be deleted, and then the code matches no PC
        });

        modelBuilder.Entity<PromoRedemptionEntity>(entity =>
        {
            entity.ToTable("PromoRedemptions");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.Kind).HasMaxLength(16).IsRequired();
            entity.Property(e => e.Value).HasColumnType("decimal(10,2)");
            entity.Property(e => e.Bonus).HasColumnType("decimal(10,2)");
            entity.Property(e => e.Discount).HasColumnType("decimal(10,2)");
            entity.Property(e => e.ActorUsername).HasMaxLength(64);
            // One use of a code per player account, enforced by the database
            entity.HasIndex(e => new { e.PromoCodeId, e.UserId }).IsUnique();
            entity.HasIndex(e => e.UserId);
            entity.HasOne<PromoCodeEntity>().WithMany().HasForeignKey(e => e.PromoCodeId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<UserEntity>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

/// <summary>
/// A promo code (spec area 2): a percent discount on the PC time of one session, or bonus money / bonus minutes
/// onto the bonus balance. Valid on the club days ValidFrom..ValidTo (both included; null = no limit), at most
/// MaxUses uses in total (null = no limit), one use per player account, optionally only in one zone. A code is
/// never deleted after a use; staff turn it off (Enabled = false). UsedCount changes only with a conditional UPDATE.
/// </summary>
public class PromoCodeEntity
{
    public const int MaxCodeLength = 32;

    public long Id { get; set; }
    /// <summary>Upper case, A-Z 0-9 - _ (see Billing/PromoCodes.Normalize).</summary>
    public string Code { get; set; } = string.Empty;
    /// <summary>percent | bonus_money | bonus_minutes (Billing/PromoKinds).</summary>
    public string Kind { get; set; } = string.Empty;
    /// <summary>Percent (1-100), money (bonus_money) or whole minutes (bonus_minutes).</summary>
    public decimal Value { get; set; }
    public DateOnly? ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }
    public int? MaxUses { get; set; }
    public int UsedCount { get; set; }
    public Guid? ZoneId { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Note { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public string? CreatedBy { get; set; }
}

/// <summary>One use of a promo code by a player account at a session start, with its ledger row.</summary>
public class PromoRedemptionEntity
{
    public long Id { get; set; }
    public long PromoCodeId { get; set; }
    public Guid UserId { get; set; }
    public Guid? SessionId { get; set; }
    public long? LedgerEntryId { get; set; }
    /// <summary>Kind and value of the code at the use.</summary>
    public string Kind { get; set; } = string.Empty;
    public decimal Value { get; set; }
    /// <summary>Bonus put on the bonus balance (bonus kinds).</summary>
    public decimal Bonus { get; set; }
    /// <summary>Discount of the start price (percent kind; 0 for open-ended time, which is priced at the end).</summary>
    public decimal Discount { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public Guid? ActorId { get; set; }
    public string? ActorUsername { get; set; }
}
