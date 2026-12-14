using Intake.Api.Infrastructure;
using Intake.Api.Infrastructure.Logging;
using Intake.Api.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.AddIntakeLogging();
builder.Services.AddIntakeServices(builder.Configuration);

var app = builder.Build();

// The migrator container runs the same image with this flag: migrate, seed, exit.
// API instances never migrate themselves (docs/decisions.md, ADR-004).
if (args.Contains(MigrationRunner.Flag))
{
    await MigrationRunner.RunAsync(app.Services, app.Lifetime.ApplicationStopping);
    return;
}

app.UseIntakePipeline();
app.Run();

/// <summary>Entry point marker, used by WebApplicationFactory in the tests.</summary>
public partial class Program;
