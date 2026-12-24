using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace NextTrain.Tests;

/// <summary>
/// A 404 is logged by the route that answered it, never by the IDs in the path, so the cause can be found privately.
/// </summary>
public class NotFoundLogTests : IDisposable
{
    private readonly ConcurrentQueue<string> _logged = new();
    private readonly WebApplicationFactory<Program> _factory;

    public NotFoundLogTests()
    {
        TestDb.CreateClean().Dispose();
        _factory = TestDb.Api(b => b.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(new CapturingLogger(_logged))));
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task NotFound_FromARoute_LogsItsTemplate_NotTheId()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/stations/place-nowhere/predictions");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var line = Assert.Single(_logged, l => l.StartsWith("404"));
        Assert.Contains("{mbtaStopId}/predictions", line);
        Assert.Contains("(GET)", line);
        Assert.DoesNotContain("place-nowhere", line);
    }

    [Fact]
    public async Task NotFound_WithNoRoute_LogsOnlyTheCleanedFirstSegment()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/wp-login.php/secret%20stuff?user=me");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var line = Assert.Single(_logged, l => l.StartsWith("404"));
        Assert.Equal("404 from no route: /wp-login.php (GET)", line);
    }

    [Fact]
    public async Task Found_LogsNothing()
    {
        using var client = _factory.CreateClient();

        await client.GetAsync("/health");

        Assert.DoesNotContain(_logged, l => l.StartsWith("404"));
    }
}
