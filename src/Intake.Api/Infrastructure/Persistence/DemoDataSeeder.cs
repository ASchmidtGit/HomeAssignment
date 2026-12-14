namespace Intake.Api.Infrastructure.Persistence;

/// <summary>
/// Idempotent seed of the demo corporations, API keys, overrides and webhook URLs.
/// Reference data (countries, currencies, default thresholds) lives in the migrations instead.
/// </summary>
public static class DemoDataSeeder
{
    public static Task SeedAsync(IntakeDbContext db, CancellationToken cancellationToken)
    {
        // Filled in once the schema exists (phase 3).
        _ = db;
        _ = cancellationToken;
        return Task.CompletedTask;
    }
}
