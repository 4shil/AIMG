using Beutl.Services;

namespace Beutl.HeadlessUITests;

// BEUTL_TELEMETRY_ENDPOINT sends traces and logs to an OTLP/HTTP collector the operator chooses. Anything that is not an absolute
// http or https URL without a query or fragment leaves export off.
[TestFixture]
public sealed class TelemetryEndpointTests
{
    [TestCase("http://localhost:4318", ExpectedResult = "http://localhost:4318")]
    [TestCase(" http://localhost:4318/ ", ExpectedResult = "http://localhost:4318")]
    [TestCase("https://collector.example/otel/", ExpectedResult = "https://collector.example/otel")]
    public string A_collector_url_replaces_the_default(string configured)
        => Telemetry.ResolveBaseUrl(configured);

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("localhost:4318")]
    [TestCase("file:///tmp/otel")]
    [TestCase("not a url")]
    [TestCase("https://collector.example/otel?token=abc")]
    [TestCase("https://collector.example/otel#part")]
    public void Anything_else_leaves_export_off(string? configured)
    {
        Assert.That(Telemetry.ResolveBaseUrl(configured), Is.Empty);
    }
}
