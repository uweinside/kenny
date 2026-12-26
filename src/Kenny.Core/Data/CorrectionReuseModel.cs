using Kenny.Core.Access;
using Kenny.Core.Maintenance;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Data;

internal static class CorrectionReuseModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<CorrectionRule>(rule =>
        {
            rule.ToTable("correction_rules", table =>
            {
                table.HasCheckConstraint("ck_correction_rules_target", """
                    target IN ('Title', 'Date', 'Correspondent', 'DocumentType', 'Tag', 'CustomField')
                    AND btrim(match) <> '' AND btrim(replacement) <> ''
                    AND (target = 'CustomField' AND btrim(target_name) <> ''
                         OR target <> 'CustomField' AND btrim(target_name) = '')
                    """);
            });
            rule.HasKey(r => r.Id);
            rule.Property(r => r.Id).ValueGeneratedNever();
            rule.HasOne<Account>().WithMany().HasForeignKey(r => r.OwnerId).OnDelete(DeleteBehavior.Restrict);
            rule.Property(r => r.TargetName).HasMaxLength(128);
            rule.Property(r => r.Match).HasMaxLength(256);
            rule.Property(r => r.Replacement).HasMaxLength(256);
            rule.Property(r => r.Reason).HasMaxLength(256);
            rule.HasIndex(r => r.OwnerId);
        });
    }
}
