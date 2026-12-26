using Kenny.Core.Access;
using Kenny.Core.Research;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Data;

internal static class ResearchWorkspaceModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<ResearchWorkspace>(workspace =>
        {
            workspace.ToTable("research_workspaces");
            workspace.HasKey(w => w.AccountId);
            workspace.Property(w => w.StateJson).HasColumnType("jsonb");
            workspace.HasOne<Account>().WithMany().HasForeignKey(w => w.AccountId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
