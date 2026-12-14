namespace Intake.Api.Infrastructure.Http;

/// <summary>Fields every RFC 9457 problem response carries, whoever produced it.</summary>
public static class ProblemDetailsDefaults
{
    public static void Apply(ProblemDetailsContext context)
    {
        context.ProblemDetails.Instance ??= context.HttpContext.Request.Path;
        context.ProblemDetails.Extensions["correlationId"] = context.HttpContext.TraceIdentifier;
    }
}
