using Serilog;
using Serilog.Formatting.Compact;

namespace Intake.Api.Infrastructure.Logging;

public static class LoggingExtensions
{
    /// <summary>Structured JSON logs on stdout; levels come from the "Serilog" configuration section.</summary>
    public static WebApplicationBuilder AddIntakeLogging(this WebApplicationBuilder builder)
    {
        builder.Services.AddSerilog((services, logger) => logger
            .ReadFrom.Configuration(builder.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            .WriteTo.Console(new RenderedCompactJsonFormatter()));

        return builder;
    }

    public static WebApplication UseIntakeRequestLogging(this WebApplication app)
    {
        app.UseSerilogRequestLogging();
        return app;
    }
}
