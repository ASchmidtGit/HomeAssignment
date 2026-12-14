using System.Net;
using Intake.Tests.Infrastructure;

namespace Intake.Tests.Smoke;

public sealed class HostSmokeTests
{
    private IntakeApiFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task SetUpAsync()
    {
        _factory = new IntakeApiFactory();
        await _factory.MigrateAndSeedAsync();
        _client = _factory.CreateClient();
    }

    [OneTimeTearDown]
    public async Task TearDownAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Test]
    public async Task Health_reports_healthy_against_the_real_database()
    {
        var response = await _client.GetAsync("/health");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Healthy"));
    }

    [Test]
    public async Task OpenApi_document_is_served()
    {
        var response = await _client.GetAsync("/openapi/v1.json");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Correlation_id_from_the_caller_is_echoed()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("X-Correlation-Id", "test-corr-123");

        var response = await _client.SendAsync(request);

        Assert.That(response.Headers.GetValues("X-Correlation-Id").Single(), Is.EqualTo("test-corr-123"));
    }

    [Test]
    public async Task Correlation_id_is_generated_when_missing_and_appears_in_problem_details()
    {
        var response = await _client.GetAsync("/does-not-exist");
        var correlationId = response.Headers.GetValues("X-Correlation-Id").Single();
        var body = await response.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
            Assert.That(correlationId, Is.Not.Empty);
            Assert.That(body, Does.Contain(correlationId));
        });
    }
}
