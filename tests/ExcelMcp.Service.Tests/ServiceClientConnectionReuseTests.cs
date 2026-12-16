using System.Collections.Concurrent;
using Sbroenne.ExcelMcp.Service.Rpc;
using Xunit;

namespace Sbroenne.ExcelMcp.Service.Tests;

[Trait("Layer", "Service")]
[Trait("Category", "Integration")]
[Trait("Feature", "ServiceClient")]
[Trait("Speed", "Fast")]
[Trait("RequiresExcel", "false")]
public sealed class ServiceClientConnectionReuseTests
{
    [Fact]
    public async Task SendAsync_TimedOutReusedCallIsNotReplayed()
    {
        var pipeName = $"excelmcp-client-reuse-timeout-{Guid.NewGuid():N}";
        var requests = new ConcurrentQueue<string>();
        var slowRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingResponse = new TaskCompletionSource<ServiceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new DaemonHost(request =>
        {
            requests.Enqueue(request.Command);
            if (request.Command == "slow.operation")
            {
                slowRequestStarted.TrySetResult();
                return pendingResponse.Task;
            }
            return Task.FromResult(new ServiceResponse { Success = true });
        });
        var hostTask = host.RunAsync(pipeName);
        using var client = new ServiceClient(pipeName, requestTimeout: TimeSpan.FromSeconds(10));
        client.EnableBatchDataConnectionReuse();

        try
        {
            Assert.True((await client.SendAsync(new ServiceRequest { Command = "sheet.list" })).Success);
            var timeout = await client.SendAsync(new ServiceRequest { Command = "slow.operation" },
                TimeSpan.FromMilliseconds(250));
            await slowRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(timeout.Success);
            Assert.Equal("Timeout", timeout.ErrorCategory);
            Assert.Collection(requests,
                command => Assert.Equal("sheet.list", command),
                command => Assert.Equal("slow.operation", command));
            Assert.False(pendingResponse.Task.IsCompleted);
        }
        finally
        {
            pendingResponse.TrySetResult(new ServiceResponse { Success = true });
            client.Dispose();
            host.RequestShutdown();
            await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task SendAsync_ReusesDataConnectionAndKeepsControlCallsOneShot()
    {
        var pipeName = $"excelmcp-client-reuse-{Guid.NewGuid():N}";
        var serverInstances = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        using var dataHost = CreateHost();
        using var controlHost = CreateHost();
        var dataHostTask = dataHost.RunAsync(pipeName);
        var controlHostTask = controlHost.RunAsync(ServiceClient.GetControlPipeName(pipeName));
        using var client = new ServiceClient(pipeName, useControlEndpoint: true);
        client.EnableBatchDataConnectionReuse();

        try
        {
            Assert.True((await client.SendAsync(new ServiceRequest { Command = "sheet.list" })).Success);
            Assert.True((await client.SendAsync(new ServiceRequest { Command = "sheet.list" })).Success);
            Assert.True((await client.SendAsync(new ServiceRequest { Command = "session.list" })).Success);
            Assert.True((await client.SendAsync(new ServiceRequest { Command = "session.list" })).Success);

            await WaitUntilAsync(() =>
                serverInstances.GetValueOrDefault(pipeName) >= 2
                && serverInstances.GetValueOrDefault(ServiceClient.GetControlPipeName(pipeName)) >= 3);
            await Task.Delay(100);

            Assert.Equal(2, serverInstances.GetValueOrDefault(pipeName));
            Assert.Equal(3, serverInstances.GetValueOrDefault(ServiceClient.GetControlPipeName(pipeName)));
            Assert.True(client.HasConnected);
        }
        finally
        {
            client.Dispose();
            dataHost.RequestShutdown();
            controlHost.RequestShutdown();
            await Task.WhenAll(dataHostTask, controlHostTask).WaitAsync(TimeSpan.FromSeconds(5));
        }

        DaemonHost CreateHost() => new(
            request => Task.FromResult(new ServiceResponse
            {
                Success = true,
                Command = request.Command
            }),
            serverFactory: name =>
            {
                serverInstances.AddOrUpdate(name, 1, static (_, count) => count + 1);
                return ServiceSecurity.CreateSecureServer(name);
            });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public async Task DefaultClient_UsesOneConnectionPerCall()
    {
        var pipeName = $"excelmcp-client-one-call-{Guid.NewGuid():N}";
        var serverInstances = 0;
        using var host = new DaemonHost(
            _ => Task.FromResult(new ServiceResponse { Success = true }),
            serverFactory: name =>
            {
                Interlocked.Increment(ref serverInstances);
                return ServiceSecurity.CreateSecureServer(name);
            });
        var hostTask = host.RunAsync(pipeName);
        using var client = new ServiceClient(pipeName);

        try
        {
            Assert.True((await client.SendAsync(new ServiceRequest { Command = "sheet.list" })).Success);
            Assert.True((await client.SendAsync(new ServiceRequest { Command = "sheet.list" })).Success);
            await WaitUntilAsync(() => Volatile.Read(ref serverInstances) >= 3);
            await Task.Delay(100);

            Assert.Equal(3, Volatile.Read(ref serverInstances));
        }
        finally
        {
            client.Dispose();
            host.RequestShutdown();
            await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
