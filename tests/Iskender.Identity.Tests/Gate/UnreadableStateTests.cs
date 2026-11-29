using System.Net;
using System.Text;
using Iskender.Core.Contracts.Configuration;
using Iskender.Core.Contracts.Errors;
using Iskender.Domain.Identity;
using Iskender.Domain.Ports;
using Iskender.Domain.Registry.Composition;
using Iskender.Identity.Tests.Fixture;
using Iskender.Infrastructure.PostgreSql.Identity;
using Iskender.Management.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Iskender.Identity.Tests.Gate;

/// <summary>
/// An unreadable installation state (ISK-0010 T022, US1.2, FR-019, operator-security contract Installation state rule 4,
/// spec Edge Cases): a host whose store is unreachable answers <c>503</c> <c>operator.state_unavailable</c> and its handler
/// never runs; a replica that has read <c>initialized</c> keeps passing the gate when the store later fails; a replica
/// that read <c>uninitialized</c> reads again on the next request; and a request that arrives while a composition start-up
/// still runs answers <c>503</c> on every admin route, the redemptions included, even with the store reachable (CONV-0010-023).
/// </summary>
public class UnreadableStateTests(OperatorFixture operators) : IClassFixture<OperatorFixture>, IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        if (operators.Postgres.UnavailableReason is null)
        {
            await operators.ResetAsync();
        }
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task AnUnreachableStoreAnswers503AndTheHandlerNeverRuns()
    {
        operators.RequirePostgreSql();
        var ran = 0;
        await using var host = await operators.HostAsync(new OperatorHostOptions
        {
            Unreachable = true,
            Map = app => app.MapIskenderOperatorSecurity("/admin/v1")
                .MapGet("/added", (HttpContext _) => Interlocked.Increment(ref ran))
                .RequireOperatorAction(OperatorActions.InstallationRead),
        });

        foreach (var path in new[] { "/admin/v1/installation", "/admin/v1/added" })
        {
            using var response = await host.Client.GetAsync(path, Token);

            await AdminRouteTests.AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, ErrorCodes.OperatorStateUnavailable);
        }

        Assert.Equal(0, ran);
        Assert.Equal(0, host.Resolver.Calls);
        Assert.All(host.Host.Logs.ById(9008), logged => Assert.Equal("operator.state_unavailable", logged.Value("Code")));
    }

    [Fact]
    public async Task AReplicaThatReadInitializedKeepsPassingTheGateWhenTheStoreLaterFails()
    {
        operators.RequirePostgreSql();
        await operators.InitializeInstallationAsync();
        var principal = await operators.PrincipalAsync();
        var state = new SwitchableState(new PostgreSqlInstallationState(operators.Factory));
        await using var host = await operators.HostAsync(new OperatorHostOptions { Services = services => services.AddSingleton<IInstallationState>(state) });

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host, principal.Value)).StatusCode);
        state.Fail = true;

        using var response = await GetAsync(host, principal.Value);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, state.Reads);
    }

    [Fact]
    public async Task AReplicaThatReadUninitializedReadsAgainOnTheNextRequest()
    {
        operators.RequirePostgreSql();
        var principal = await operators.PrincipalAsync();
        var state = new SwitchableState(new PostgreSqlInstallationState(operators.Factory));
        await using var host = await operators.HostAsync(new OperatorHostOptions { Services = services => services.AddSingleton<IInstallationState>(state) });

        await AdminRouteTests.AssertErrorAsync(await GetAsync(host, principal.Value), HttpStatusCode.Forbidden, ErrorCodes.OperatorUninitialized);
        state.Fail = true;
        await AdminRouteTests.AssertErrorAsync(await GetAsync(host, principal.Value), HttpStatusCode.ServiceUnavailable, ErrorCodes.OperatorStateUnavailable);
        state.Fail = false;
        await operators.InitializeInstallationAsync();

        using var response = await GetAsync(host, principal.Value);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, state.Reads);
    }

    // The spec's edge case: "A request arrives at a replica during its start, before composition finishes: the gate cannot
    // read the state and answers 503." The store is reachable and the installation initialized, so without the start-up
    // check the installation route answers 200 and a redemption runs (T083, CONV-0010-023).
    [Fact]
    public async Task ARequestWhileAStartUpRunsAnswers503OnEveryAdminRouteThen200OnceStarted()
    {
        operators.RequirePostgreSql();
        await operators.InitializeInstallationAsync();
        var principal = await operators.PrincipalAsync();
        var startup = new BlockingStartup();
        var ran = 0;
        await using var host = await operators.HostAsync(new OperatorHostOptions
        {
            Start = false,
            Services = services =>
            {
                // As the container entry point does, so the server answers while the start-ups run.
                services.Configure<HostOptions>(options => options.ServicesStartConcurrently = true);
                CompositionServices.AddModule(services, new CompositionModule(BlockingStartup.Module, [], []));
                services.AddSingleton<ICompositionStartup>(startup);
            },
            Map = app =>
            {
                var group = app.MapIskenderOperatorSecurity("/admin/v1");
                group.MapGet("/added", (HttpContext _) => Interlocked.Increment(ref ran)).AllowAnonymousOperatorEndpoint("control-plane.traffic.public");
            },
        });
        var start = host.Host.StartAsync(Token);
        await startup.Entered.WaitAsync(Token);
        Assert.Equal(CompositionPhase.Starting, host.Services.GetRequiredService<CompositionStatus>().Phase);

        var requests = new Func<HttpRequestMessage>[]
        {
            () => Authenticated(HttpMethod.Get, "/admin/v1/installation", principal.Value),
            () => new HttpRequestMessage(HttpMethod.Get, "/admin/v1/added"),
            () => Redemption("/admin/v1/bootstrap"),
            () => Redemption("/admin/v1/recovery"),
        };
        foreach (var request in requests)
        {
            using var response = await host.Client.SendAsync(request(), Token);

            await AdminRouteTests.AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, ErrorCodes.OperatorStateUnavailable);
        }

        Assert.Equal(0, ran);
        Assert.Equal(0, host.Resolver.Calls);
        Assert.Equal(4, host.Host.Logs.ById(9008).Count);
        Assert.False(start.IsCompleted);

        startup.Release.SetResult();
        await start;
        using var started = await host.Client.SendAsync(Authenticated(HttpMethod.Get, "/admin/v1/installation", principal.Value), Token);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
    }

    private static HttpRequestMessage Authenticated(HttpMethod method, string path, string principal)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(TestOperatorPrincipalResolver.Header, principal);
        return request;
    }

    private static HttpRequestMessage Redemption(string path) => new(HttpMethod.Post, path)
    {
        Content = new StringContent(
            "{\"token\":\"" + new IssuedOperatorToken(OperatorTokenText.Generate(path.EndsWith("recovery", StringComparison.Ordinal) ? OperatorTokenPurpose.Recovery : OperatorTokenPurpose.Bootstrap), DateTimeOffset.UtcNow).Reveal() + "\"}",
            Encoding.UTF8,
            "application/json"),
    };

    private static Task<HttpResponseMessage> GetAsync(OperatorHost host, string principal)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/admin/v1/installation");
        request.Headers.Add(TestOperatorPrincipalResolver.Header, principal);
        return host.Client.SendAsync(request, Token);
    }

    /// <summary>A composition start-up that holds the host's start until the test releases it.</summary>
    private sealed class BlockingStartup : ICompositionStartup
    {
        public const string Module = "fixture-blocking";

        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public string ModuleName => Module;

        public async ValueTask StartAsync(ConfigurationSnapshot snapshot, CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    /// <summary>The real store, which can be switched to fail as an unreachable one does.</summary>
    private sealed class SwitchableState(IInstallationState inner) : IInstallationState
    {
        private int _reads;

        public bool Fail { get; set; }

        public int Reads => Volatile.Read(ref _reads);

        public ValueTask<InstallationStatus> ReadAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            return Fail ? throw new GatewayException(ErrorCodes.PersistenceUnavailable) : inner.ReadAsync(cancellationToken);
        }
    }
}
