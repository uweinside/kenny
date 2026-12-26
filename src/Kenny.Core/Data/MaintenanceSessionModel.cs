using Kenny.Core.Access;
using Kenny.Core.Maintenance;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Data;

internal static class MaintenanceSessionModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<MaintenanceSession>(session =>
        {
            session.ToTable("maintenance_sessions");
            session.HasKey(s => s.Id);
            session.HasOne<Account>().WithMany().HasForeignKey(s => s.OwnerId).OnDelete(DeleteBehavior.Restrict);
            session.HasMany(s => s.Items).WithOne().HasForeignKey(i => i.SessionId).OnDelete(DeleteBehavior.Cascade);
            session.HasIndex(s => new { s.OwnerId, s.State, s.Updated });
        });
        model.Entity<MaintenanceSessionItem>(item =>
        {
            item.ToTable("maintenance_session_items");
            item.HasKey(i => i.Id);
            item.Property(i => i.EvidenceJson).HasColumnType("jsonb");
            item.Property(i => i.Problem).HasMaxLength(128);
            item.HasIndex(i => new { i.SessionId, i.Rank }).IsUnique();
            item.HasMany(i => i.Changes).WithOne().HasForeignKey(c => c.ItemId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<MaintenanceSessionChange>(change =>
        {
            change.ToTable("maintenance_session_changes");
            change.HasKey(c => c.Id);
            change.Property(c => c.DraftJson).HasColumnType("jsonb");
            change.HasIndex(c => new { c.ItemId, c.DocumentId }).IsUnique();
        });
    }
}
