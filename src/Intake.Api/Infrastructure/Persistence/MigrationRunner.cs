using Microsoft.EntityFrameworkCore;

namespace Intake.Api.Infrastructure.Persistence;

/// <summary>
/// Applies pending EF Core migrations and the demo seed, then returns. Runs in the one-shot
/// "migrator" container. EF Core takes a database lock while migrating, so two migrators
/// started at once do not collide: the second waits and finds nothing left to do.
/// </summary>
public static class MigrationRunner
{
    public const string Flag = "--migrate-and-seed";

    public static async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MigrationRunner));
        var db = scope.ServiceProvider.GetRequiredService<IntakeDbContext>();

        logger.LogInformation("Applying migrations");
        await db.Database.MigrateAsync(cancellationToken);

        logger.LogInformation("Seeding demo data");
        await DemoDataSeeder.SeedAsync(db, cancellationToken);

        logger.LogInformation("Database is up to date");
    }
}
