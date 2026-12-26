using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Kenny.Core.Data;

/// <summary>
/// Lets <c>dotnet ef migrations add</c> build the model without starting Kenny, which would connect and migrate. Adding a
/// migration does not connect, so the connection string holds no password; Kenny applies migrations itself at start.
/// </summary>
public sealed class KennyDbDesignTimeFactory : IDesignTimeDbContextFactory<KennyDb>
{
    public KennyDb CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder<KennyDb>();
        KennyDb.Configure(builder, "Host=localhost;Database=kenny");
        return new KennyDb(builder.Options);
    }
}
