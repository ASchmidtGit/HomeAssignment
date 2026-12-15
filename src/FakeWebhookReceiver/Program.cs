using System.Collections.Concurrent;
using System.Text.Json;

// Fake webhook receiver for local runs and demos. It stands in for an insurer's endpoint:
//   POST /hooks/{name}  records the call and answers 200
//   POST /hooks/fail    records the call and answers 500     (shows retries with backoff)
//   POST /hooks/slow    records the call, then waits longer than the sender's timeout
//                       (shows that one slow corporation does not delay the others)
//   GET  /hooks         lists the most recent calls, newest first
//   DELETE /hooks       clears the list
var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();

var app = builder.Build();

const int maxKept = 500;
var slowDelay = TimeSpan.FromSeconds(app.Configuration.GetValue("SlowDelaySeconds", 10));
var received = new ConcurrentQueue<ReceivedWebhook>();

app.MapPost("/hooks/{name}", async (string name, HttpRequest request, ILogger<Program> logger, CancellationToken ct) =>
{
    using var reader = new StreamReader(request.Body);
    var body = await reader.ReadToEndAsync(ct);

    received.Enqueue(new ReceivedWebhook(name, DateTimeOffset.UtcNow, ParseOrRaw(body)));
    while (received.Count > maxKept)
    {
        received.TryDequeue(out _);
    }

    logger.LogInformation("Webhook {Name} received {Body}", name, body);

    switch (name)
    {
        case "fail":
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        case "slow":
            try
            {
                await Task.Delay(slowDelay, ct);
            }
            catch (OperationCanceledException)
            {
                // The sender gave up (timeout). That is the point of this endpoint.
                return Results.Empty;
            }

            return Results.Ok();
        default:
            return Results.Ok();
    }
});

app.MapGet("/hooks", () => received.Reverse());
app.MapDelete("/hooks", () =>
{
    received.Clear();
    return Results.NoContent();
});
app.MapGet("/health", () => "Healthy");

app.Run();

static object ParseOrRaw(string body)
{
    try
    {
        return JsonDocument.Parse(body).RootElement.Clone();
    }
    catch (JsonException)
    {
        return body;
    }
}

internal sealed record ReceivedWebhook(string Hook, DateTimeOffset ReceivedAtUtc, object Body);
