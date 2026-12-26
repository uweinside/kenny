using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Kenny.RecoveryRehearsal;

internal static class Program
{
    const string ConnectionVariable = "KENNY_RECOVERY_CONNECTION";

    static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length != 2 || args[0] is not ("seed" or "verify"))
            {
                Console.Error.WriteLine(
                    "Usage: dotnet run --project tools/Kenny.RecoveryRehearsal -- <seed|verify> <data-folder>");
                return 2;
            }

            var connection = Environment.GetEnvironmentVariable(ConnectionVariable);
            if (string.IsNullOrWhiteSpace(connection))
            {
                Console.Error.WriteLine($"{ConnectionVariable} is required.");
                return 2;
            }

            var factory = new RecoveryDatabaseFactory(connection);
            if (args[0] == "seed")
            {
                var manifest = await RecoveryRehearsal.SeedAsync(factory, args[1], CancellationToken.None);
                Console.WriteLine($"Seeded {manifest.Files.Count} synthetic recovery files, two jobs and one document.");
            }
            else
            {
                var manifest = await RecoveryRehearsal.VerifyAsync(factory, args[1], CancellationToken.None);
                Console.WriteLine($"Verified {manifest.Files.Count} recovery files, two jobs and one document.");
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Recovery rehearsal failed: {e.Message}");
            return 1;
        }
    }

    sealed class RecoveryDatabaseFactory(string connectionString) : IDbContextFactory<KennyDb>
    {
        public KennyDb CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<KennyDb>();
            KennyDb.Configure(options, connectionString);
            return new KennyDb(options.Options);
        }
    }
}
