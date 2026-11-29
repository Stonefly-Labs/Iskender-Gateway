using System.Collections.Concurrent;
using System.Text;
using Iskender.Container.Tests.Fixture;
using Iskender.ControlPlane.Host;
using Iskender.Domain.Identity;
using Iskender.Infrastructure.Container;
using Iskender.Infrastructure.Container.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Iskender.Container.Tests.Telemetry;

/// <summary>
/// ISK-0010 T084 (CONV-0010-024; FR-037, FR-038, container contract Telemetry rule 1): a command's container, such as
/// <c>bootstrap</c>'s, gets the entry point's OpenTelemetry subscription, so a token issue's
/// <c>iskender.identity.tokens.issued</c>, recorded by the shipped operator telemetry with its <c>purpose</c>, reaches the
/// OTLP exporter when the container is disposed. Before the fix nothing subscribed in a command, and the collector received
/// no metrics.
/// </summary>
public class CommandTelemetryTests
{
    private const string Probe = "fixture-record-issue";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACommandsTokenIssueMetricIsExportedWithItsPurpose()
    {
        await using var collector = await OtlpCollector.StartAsync();
        using var host = new ContainerTestHost().WithDocument(sections: PlaneDefinitions.Persistence);
        host.Environment[ContainerTelemetry.EndpointVariable] = collector.Endpoint;
        host.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
        var shipped = ControlPlaneDefinition.Create();
        var definition = shipped with
        {
            Commands = new Dictionary<string, ContainerCommand>(shipped.Commands) { [Probe] = RecordIssueAsync },
        };

        var exitCode = await host.RunAsync(definition, Probe);

        Assert.Equal(ExitCodes.Success, exitCode);
        var metrics = collector.Bodies("/v1/metrics");
        Assert.Contains(metrics, body => Contains(body, "iskender.identity.tokens.issued") && Contains(body, "purpose") && Contains(body, "bootstrap"));
        Assert.Contains(metrics, body => Contains(body, "iskender-control-plane"));
    }

    // What bootstrap does after its issue commits: the shipped OperatorTelemetry, resolved from the command's container,
    // records the issue, and the container is disposed when the command returns. The type is internal to
    // Iskender.Management, so it is reached by name, as TelemetryTests reaches the adapters' source names.
    private static async ValueTask<int> RecordIssueAsync(IReadOnlyList<string> args, ContainerCommandContext context, CancellationToken cancellationToken)
    {
        await using var services = context.BuildServices();
        var type = typeof(Iskender.Management.Security.OperatorSecurityServiceCollectionExtensions).Assembly
            .GetType("Iskender.Management.Security.OperatorTelemetry", throwOnError: true)!;
        var telemetry = services.GetService(type) ?? throw new InvalidOperationException("OperatorTelemetry is not registered.");
        type.GetMethod("RecordIssued")!.Invoke(telemetry, [OperatorTokenPurpose.Bootstrap, 1]);
        return ExitCodes.Success;
    }

    private static bool Contains(byte[] body, string text) => body.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;

    /// <summary>An OTLP/HTTP collector on a loopback port that answers <c>200</c> to every request and keeps each body by path.</summary>
    private sealed class OtlpCollector : IAsyncDisposable
    {
        private readonly ConcurrentQueue<(string Path, byte[] Body)> _received = new();
        private readonly WebApplication _application;

        private OtlpCollector(WebApplication application) => _application = application;

        public string Endpoint => _application.Urls.Single();

        public static async Task<OtlpCollector> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var application = builder.Build();
            var collector = new OtlpCollector(application);
            application.Run(async context =>
            {
                using var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body, context.RequestAborted);
                collector._received.Enqueue((context.Request.Path.Value ?? "", body.ToArray()));
                context.Response.StatusCode = StatusCodes.Status200OK;
            });
            await application.StartAsync(Token);
            return collector;
        }

        public IReadOnlyList<byte[]> Bodies(string path) => [.. _received.Where(entry => entry.Path == path).Select(entry => entry.Body)];

        public ValueTask DisposeAsync() => _application.DisposeAsync();
    }
}
