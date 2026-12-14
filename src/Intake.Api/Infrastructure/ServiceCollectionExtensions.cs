using Intake.Api.Infrastructure.Http;
using Intake.Api.Infrastructure.Logging;
using Intake.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Intake.Api.Infrastructure;

public static class ServiceCollectionExtensions
{
    public const string ConnectionStringName = "Intake";

    public static IServiceCollection AddIntakeServices(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException($"Connection string '{ConnectionStringName}' is not configured.");

        services.AddDbContext<IntakeDbContext>(options => options.UseSqlServer(connectionString));

        // Every time-dependent rule reads the clock through TimeProvider, so tests can inject a fake one.
        services.AddSingleton(TimeProvider.System);

        services.AddProblemDetails(options => options.CustomizeProblemDetails = ProblemDetailsDefaults.Apply);
        services.AddOpenApi();
        services.AddHealthChecks().AddDbContextCheck<IntakeDbContext>("database");

        return services;
    }

    public static WebApplication UseIntakePipeline(this WebApplication app)
    {
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseIntakeRequestLogging();
        app.UseExceptionHandler();
        app.UseStatusCodePages();

        app.MapOpenApi();
        app.MapHealthChecks("/health");

        return app;
    }
}
