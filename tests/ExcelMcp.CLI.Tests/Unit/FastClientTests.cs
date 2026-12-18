using System.IO.Pipes;
using System.Text.Json;
using FastCli;
using Sbroenne.ExcelMcp.CLI.Infrastructure;
using Sbroenne.ExcelMcp.Service;
using Sbroenne.ExcelMcp.Service.Rpc;
using StreamJsonRpc;
using Xunit;

namespace Sbroenne.ExcelMcp.CLI.Tests.Unit;

[Trait("Layer", "CLI")]
[Trait("Category", "Unit")]
[Trait("Feature", "FastClient")]
[Trait("Speed", "Fast")]
[Trait("RequiresExcel", "false")]
[Collection("Sequential")]
public sealed class FastClientTests
{
    [Fact]
    public async Task RoundTrip_UsesRealDaemonTargetAndNeverStartsOffice()
    {
        var target = new DaemonRpcTarget(_ => Task.FromResult(new ServiceResponse
        {
            Success = true,
            Result = """{"success":true,"sessions":[]}"""
        }))
        { FastCli = FastInvocation.RunAsync };
        var reply = await ExchangeAsync(target, ["session", "list"], TextReader.Null);
        Assert.NotNull(reply);
        Assert.Equal(0, reply.ExitCode);
        Assert.Contains("\"sessions\"", reply.Output);
        Assert.Empty(reply.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("--input")]
    [InlineData("-i")]
    public async Task Batch_CapturesAndClearsSessionAndStopsOnFailure(string? option)
    {
        const string input = """
            {"command":"session.create","args":{"filePath":"sample.xlsx"}}
            {"command":"session.save"}
            {"command":"session.close"}
            {"command":"session.save"}
            {"command":"session.list"}
            """;
        List<string?> sessions = [];
        var reply = await FastInvocation.RunAsync(option is null ? ["batch", "--stop-on-error"]
            : ["batch", option, "-", "--stop-on-error"], input, request =>
            {
                sessions.Add(request.SessionId);
                return Task.FromResult(new ServiceResponse
                {
                    Success = sessions.Count < 4,
                    Result = """{"success":true,"sessionId":"captured"}""",
                    ErrorMessage = sessions.Count < 4 ? null : "No active session"
                });
            }, CancellationToken.None);
        Assert.Equal("1", reply[0]);
        Assert.Equal([null, "captured", "captured", null], sessions);
        Assert.Equal(4, reply[1].Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("No active session", reply[1]);
    }

    [Fact]
    public async Task ConcurrentCommands_DoNotShareOutput()
    {
        async Task<string[]> Invoke(string id) => await FastInvocation.RunAsync(["batch", "-s", id],
            """{"command":"session.save"}""", async request =>
            {
                await Task.Yield();
                return new ServiceResponse { Success = true, Result = $"{{\"success\":true,\"id\":\"{request.SessionId}\"}}" };
            }, CancellationToken.None);
        var replies = await Task.WhenAll(Invoke("first"), Invoke("second"));
        Assert.Contains("first", replies[0][1]);
        Assert.DoesNotContain("second", replies[0][1]);
        Assert.Contains("second", replies[1][1]);
        Assert.DoesNotContain("first", replies[1][1]);
    }

    [Fact]
    public async Task UnsupportedRoutes_NeverEnterCommandRunner()
    {
        Assert.True(FastRoute.Eligible(["run", "--allowed", "[]"]));
        Assert.True(FastRoute.Eligible(["choose", "--model", "ms11"]));
        Assert.True(FastRoute.Eligible(["verify", "--expect", "done"]));
        Assert.False(FastRoute.Eligible(["run", "--output", "file"]));
        Assert.False(FastRoute.Eligible(["batch", "--help"]));
        Assert.False(FastRoute.Eligible(["batch", "--stop-on-eror"]));
        Assert.False(FastRoute.Eligible(["batch", "--input", "--stop-on-error"]));
        Assert.False(FastRoute.Eligible(["batch", "--input=-", "-i", "other.json"]));
        Assert.False(FastRoute.Eligible(["run", "-s", "S", "--goal", "test", "--allowed", "[]", "--steps-json", "-"]));
        await Assert.ThrowsAsync<ArgumentException>(() => FastInvocation.RunAsync(
            ["service", "run"], "", _ => throw new InvalidOperationException(), CancellationToken.None));
    }

    [Fact]
    public async Task MissingOrIncompatibleDaemon_LeavesStdinForManagedFallback()
    {
        using var input = new StringReader("untouched");
        Assert.Null(await FastClient.TryRunAsync(Guid.NewGuid().ToString("N"), ["batch"], input));
        Assert.Null(await ExchangeAsync(new object(), ["batch"], input));
        Assert.Null(await ExchangeAsync(new Probe("different"), ["batch"], input));
        Assert.Equal("untouched", input.ReadToEnd());
    }

    [Fact]
    public async Task FailureAfterDispatch_DoesNotReturnFallback()
    {
        var probe = new Probe(FastRoute.Fingerprint());
        using var input = new StringReader("one write");
        var reply = await ExchangeAsync(probe, ["batch"], input);
        Assert.NotNull(reply);
        Assert.Equal(1, reply.ExitCode);
        using var json = JsonDocument.Parse(reply.Output);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("ServiceUnavailable", json.RootElement.GetProperty("error").GetProperty("category").GetString());
        Assert.Contains("Lost the result", json.RootElement.GetProperty("error").GetProperty("innerError").GetString());
        Assert.Equal("unknown", json.RootElement.GetProperty("partialState").GetProperty("outcome").GetString());
        Assert.Equal(["one write"], probe.Received);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessLocalAuth_DeclinesWarmDispatch(bool viaFile)
    {
        const string config = "EXCELMCP_DECISION_CONFIG";
        const string auth = "EXCELMCP_DECISION_AUTH";
        var priorConfig = Environment.GetEnvironmentVariable(config);
        var priorAuth = Environment.GetEnvironmentVariable(auth);
        var priorEnabled = Environment.GetEnvironmentVariable("EXCELMCP_DECISIONS");
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, viaFile ? """{"auth":"env:EXAMPLE"}""" : "{}");
            Environment.SetEnvironmentVariable(config, path);
            Environment.SetEnvironmentVariable(auth, viaFile ? null : "env:EXAMPLE");
            Environment.SetEnvironmentVariable("EXCELMCP_DECISIONS", "on");
            var probe = await FastInvocation.RunAsync([], "", _ => throw new InvalidOperationException(), CancellationToken.None);
            Assert.Empty(probe);
            var result = await FastInvocation.RunAsync(["choose", "-s", "fake", "--goal", "test", "--allow-cloud"], "",
                _ => throw new InvalidOperationException("Unexpected workbook access"), CancellationToken.None);
            Assert.Equal("1", result[0]);
            Assert.Contains("Process-local decision authentication", result[1]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(auth, priorAuth);
            Environment.SetEnvironmentVariable(config, priorConfig);
            Environment.SetEnvironmentVariable("EXCELMCP_DECISIONS", priorEnabled);
            File.Delete(path);
        }
    }

    private sealed class Probe(string fingerprint, Action? disconnect = null)
    {
        internal List<string> Received { get; } = [];

        [JsonRpcMethod("fastCli.v1")]
        public string[] Invoke(string[] args, string stdin)
        {
            if (args.Length == 0)
                return [fingerprint];
            Received.Add(stdin);
            disconnect?.Invoke();
            throw new IOException("Lost the result.");
        }
    }

    [Fact]
    public async Task SessionList_WhenDaemonHasStopped_ReportsAnEmptyListAndNoError()
    {
        var reply = await ExchangeAsync(null, ["session", "list"], TextReader.Null);
        Assert.NotNull(reply);
        Assert.Equal(0, reply.ExitCode);
        using var json = JsonDocument.Parse(reply.Output);
        Assert.False(json.RootElement.TryGetProperty("error", out _));
        var data = json.RootElement.GetProperty("data");
        Assert.Equal("stopped", data.GetProperty("daemonState").GetString());
        Assert.Empty(data.GetProperty("sessions").EnumerateArray());
    }

    private static async Task<FastClient.Reply?> ExchangeAsync(object? target, string[] args, TextReader reader)
    {
        var name = Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var connected = server.WaitForConnectionAsync(timeout.Token);
        var pending = FastClient.TryRunAsync(name, args, reader);
        await connected;
        using var rpc = JsonRpc.Attach(server, target ?? new Probe(FastRoute.Fingerprint(), server.Dispose));
        return await pending.WaitAsync(timeout.Token);
    }
}
