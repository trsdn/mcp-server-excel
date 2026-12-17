using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Sbroenne.ExcelMcp.McpServer.ServiceBridge;
using Sbroenne.ExcelMcp.McpServer.Tools;
using Sbroenne.ExcelMcp.Service;
using Xunit;
using Bridge = Sbroenne.ExcelMcp.McpServer.ServiceBridge.ServiceBridge;

namespace Sbroenne.ExcelMcp.McpServer.Tests.Unit;

[Collection("Sequential")]
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
[Trait("Layer", "McpServer")]
[Trait("Feature", "LocalDecision")]
[Trait("RequiresExcel", "false")]
public sealed class ExcelDecisionToolTests
{
    [Fact]
    public async Task ExcelChoose_WhenDecisionsAreDisabledDoesNotAcquireBackend()
    {
        var previousSetting = Environment.GetEnvironmentVariable("EXCELMCP_DECISIONS");
        Environment.SetEnvironmentVariable("EXCELMCP_DECISIONS", "off");
        try
        {
            using var bridge = new Bridge(() =>
                throw new InvalidOperationException("The backend must not be acquired."));

            var result = await ExcelDecisionTool.ExcelChoose(
                DecisionAction.Suggest, bridge, "session-1", "rename the summary sheet");

            Assert.True(result.IsError);
            using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
                Assert.Single(result.Content)).Text);
            Assert.False(json.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("InvalidInput", json.RootElement.GetProperty("errorCategory").GetString());
            Assert.Equal("session-1", json.RootElement.GetProperty("workbook_session_id").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("EXCELMCP_DECISIONS", previousSetting);
        }
    }

    [Fact]
    public async Task ExcelChoose_UnsuccessfulSheetListReturnsTheServiceFailure()
    {
        using var settings = new DecisionEnvironment("http://127.0.0.1:1/decision/");
        var backend = new Backend(_ => Task.FromResult(new ServiceResponse
        {
            Success = true,
            Result = """{"success":false,"errorCategory":"Connectivity","errorMessage":"Worksheet listing failed."}"""
        }));
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest, bridge, "session-1", "rename the summary sheet");

        Assert.True(result.IsError);
        Assert.Equal("sheet.list", Assert.Single(backend.Requests).Command);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("Connectivity", json.RootElement.GetProperty("errorCategory").GetString());
        Assert.Equal("Worksheet listing failed.", json.RootElement.GetProperty("errorMessage").GetString());
    }

    [Fact]
    public async Task ExcelChoose_TooManyWorksheetsReturnsClearErrorWithoutPartialDecision()
    {
        using var settings = new DecisionEnvironment("http://127.0.0.1:1/decision/");
        var backend = new Backend(_ => Task.FromResult(new ServiceResponse
        {
            Success = true,
            Result = JsonSerializer.Serialize(new
            {
                success = true,
                worksheets = Enumerable.Range(0, 51).Select(index => new { name = $"Sheet{index}" })
            })
        }));
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest, bridge, "session-1", "rename the summary sheet");

        Assert.True(result.IsError);
        Assert.Equal("sheet.list", Assert.Single(backend.Requests).Command);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("at most 50 worksheets", json.RootElement.GetProperty("errorMessage").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExcelChoose_WithStepsMapsEachStepInOneDecisionCall()
    {
        using var server = new DecisionHttpServer();
        using var settings = new DecisionEnvironment(server.Endpoint);
        var responder = server.RespondAsync(HttpStatusCode.OK, """
            {"answers":{
              "q0":{"choice":"c0","confidence":0.97},
              "q1":{"choice":"c0","confidence":0.96},
              "q2":{"choice":"c1","confidence":0.95},
              "q3":{"choice":"c2","confidence":0.94}
            },"usage":{"input_tokens":11,"output_tokens":5}}
            """);
        var backend = SuccessfulSheetListBackend("""{"success":true,"worksheets":[{"name":"Sales"},{"name":"Summary"}]}""");
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest, bridge, "session-1", "update the workbook",
            steps: CreateSteps("rename Sales", "delete Summary"));

        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.IsError);
        Assert.Equal("sheet.list", Assert.Single(backend.Requests).Command);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        var root = json.RootElement;
        Assert.Equal("selected", root.GetProperty("outcome").GetString());
        Assert.Equal("mcp-test", root.GetProperty("model").GetString());
        Assert.Equal(11, root.GetProperty("inputTokens").GetInt32());
        Assert.Equal(5, root.GetProperty("outputTokens").GetInt32());
        Assert.True(root.GetProperty("decisionMs").GetInt64() >= 0);
        var steps = root.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal(2, steps.Length);
        Assert.Equal(1, steps[0].GetProperty("step").GetInt32());
        Assert.Equal("rename Sales", steps[0].GetProperty("text").GetString());
        Assert.Equal("selected", steps[0].GetProperty("outcome").GetString());
        Assert.Equal("Sales", steps[0].GetProperty("target").GetString());
        Assert.Equal("sheet.rename", steps[0].GetProperty("action").GetString());
        Assert.Equal(0.97, steps[0].GetProperty("targetConfidence").GetDouble());
        Assert.Equal(0.96, steps[0].GetProperty("actionConfidence").GetDouble());
        Assert.Equal("mcp-test", steps[0].GetProperty("model").GetString());
        Assert.Equal(2, steps[1].GetProperty("step").GetInt32());
        Assert.Equal("delete Summary", steps[1].GetProperty("text").GetString());
        Assert.Equal("selected", steps[1].GetProperty("outcome").GetString());
        Assert.Equal("Summary", steps[1].GetProperty("target").GetString());
        Assert.Equal("sheet.delete", steps[1].GetProperty("action").GetString());
    }

    [Fact]
    public async Task ExcelChoose_WithOneLowConfidenceStepReturnsPartialWithoutTargetForThatStep()
    {
        using var server = new DecisionHttpServer();
        using var settings = new DecisionEnvironment(server.Endpoint);
        var responder = server.RespondAsync(HttpStatusCode.OK, """
            {"answers":{
              "q0":{"choice":"c0","confidence":0.97},
              "q1":{"choice":"c0","confidence":0.96},
              "q2":{"choice":"c1","confidence":0.6},
              "q3":{"choice":"c2","confidence":0.95}
            }}
            """);
        var backend = SuccessfulSheetListBackend("""{"success":true,"worksheets":[{"name":"Sales"},{"name":"Summary"}]}""");
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest, bridge, "session-1", "update the workbook",
            steps: CreateSteps("rename Sales", "delete Summary"));

        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.IsError);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        var root = json.RootElement;
        Assert.Equal("partial", root.GetProperty("outcome").GetString());
        var steps = root.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal("selected", steps[0].GetProperty("outcome").GetString());
        Assert.Equal("Sales", steps[0].GetProperty("target").GetString());
        Assert.Equal("abstained", steps[1].GetProperty("outcome").GetString());
        Assert.False(steps[1].TryGetProperty("target", out _));
        Assert.False(steps[1].TryGetProperty("action", out _));
        Assert.Equal(0.6, steps[1].GetProperty("targetConfidence").GetDouble());
        Assert.Equal(0.95, steps[1].GetProperty("actionConfidence").GetDouble());
    }

    [Fact]
    public async Task ExcelChoose_ExecuteAbstainedStepBlocksAllActions()
    {
        using var server = new DecisionHttpServer();
        using var settings = new DecisionEnvironment(server.Endpoint);
        var responder = server.RespondAsync(HttpStatusCode.OK, """
            {"answers":{
              "q0":{"choice":"c0","confidence":0.97},
              "q1":{"choice":"c0","confidence":0.96},
              "q2":{"choice":"c1","confidence":0.6},
              "q3":{"choice":"c2","confidence":0.95}
            }}
            """);
        var backend = SuccessfulSheetListBackend(
            """{"success":true,"worksheets":[{"name":"Sales"},{"name":"Summary"}]}""");
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest,
            bridge,
            "session-1",
            "update the workbook",
            steps: CreateJsonSteps("""
                [{"text":"rename sales","args":{"newName":"FY27 Sales"}},{"text":"delete summary","args":{}}]
                """),
            execute: true);

        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsError);
        Assert.Equal("sheet.list", Assert.Single(backend.Requests).Command);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("step 2 abstained", json.RootElement.GetProperty("errorMessage").GetString(),
            StringComparison.Ordinal);
        Assert.Equal("notExecuted", json.RootElement.GetProperty("partialState").GetProperty("outcome").GetString());
        var steps = json.RootElement.GetProperty("steps").EnumerateArray().ToArray();
        Assert.All(steps, step => Assert.False(step.GetProperty("executed").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, steps[0].GetProperty("error").ValueKind);
        Assert.Contains("step 2 abstained", steps[1].GetProperty("error").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExcelChoose_ExecutePrevalidatesSelectedArgsBeforeSendingAnyAction()
    {
        using var server = new DecisionHttpServer();
        using var settings = new DecisionEnvironment(server.Endpoint);
        var responder = server.RespondAsync(HttpStatusCode.OK, """
            {"answers":{
              "q0":{"choice":"c0","confidence":0.97},
              "q1":{"choice":"c0","confidence":0.96},
              "q2":{"choice":"c1","confidence":0.97},
              "q3":{"choice":"c2","confidence":0.96}
            }}
            """);
        var backend = SuccessfulSheetListBackend(
            """{"success":true,"worksheets":[{"name":"Sales"},{"name":"Summary"}]}""");
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest,
            bridge,
            "session-1",
            "update the workbook",
            steps: CreateJsonSteps("""
                [{"text":"rename sales","args":{"newName":"FY27 Sales"}},{"text":"delete summary","args":{"newName":"unused"}}]
                """),
            execute: true);

        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsError);
        Assert.Equal("sheet.list", Assert.Single(backend.Requests).Command);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("InvalidInput", json.RootElement.GetProperty("errorCategory").GetString());
        Assert.Equal("notExecuted", json.RootElement.GetProperty("partialState").GetProperty("outcome").GetString());
        var steps = json.RootElement.GetProperty("steps").EnumerateArray().ToArray();
        Assert.All(steps, step => Assert.False(step.GetProperty("executed").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, steps[0].GetProperty("error").ValueKind);
        Assert.Contains("'newName'", steps[1].GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task ExcelChoose_InvalidStepsAreRejectedBeforeAcquiringBackend(string step)
    {
        using var settings = new DecisionEnvironment("http://127.0.0.1:1/decision/");
        var backend = SuccessfulSheetListBackend();
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest, bridge, "session-1", "update the workbook",
            steps: CreateSteps(step));

        Assert.True(result.IsError);
        Assert.Empty(backend.Requests);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("1-200", json.RootElement.GetProperty("errorMessage").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(11, 1)]
    [InlineData(1, 201)]
    public async Task ExcelChoose_StepCountAndLengthLimitsAreRejectedBeforeAcquiringBackend(
        int stepCount, int stepLength)
    {
        using var settings = new DecisionEnvironment("http://127.0.0.1:1/decision/");
        var backend = SuccessfulSheetListBackend();
        using var bridge = new Bridge(() => backend);
        var steps = Enumerable.Repeat(new string('x', stepLength), stepCount).ToArray();

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest, bridge, "session-1", "update the workbook", steps: CreateSteps(steps));

        Assert.True(result.IsError);
        Assert.Empty(backend.Requests);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("steps", json.RootElement.GetProperty("errorMessage").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExcelChoose_UnknownStepArgsAreRejectedBeforeAcquiringBackend()
    {
        using var settings = new DecisionEnvironment("http://127.0.0.1:1/decision/");
        var backend = SuccessfulSheetListBackend();
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest,
            bridge,
            "session-1",
            "update the workbook",
            steps: CreateJsonSteps("""[{"text":"move a sheet","args":{"position":2}}]"""));

        Assert.True(result.IsError);
        Assert.Empty(backend.Requests);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("only string values", json.RootElement.GetProperty("errorMessage").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExcelChoose_HttpFailurePropagatesInsteadOfAbstaining()
    {
        using var server = new DecisionHttpServer();
        using var settings = new DecisionEnvironment(server.Endpoint);
        var responder = server.RespondAsync(HttpStatusCode.ServiceUnavailable);
        var backend = SuccessfulSheetListBackend();
        using var bridge = new Bridge(() => backend);

        await Assert.ThrowsAsync<HttpRequestException>(() => ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest, bridge, "session-1", "rename the summary sheet"));
        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("sheet.list", Assert.Single(backend.Requests).Command);
    }

    [Fact]
    public async Task ExcelChoose_CancelledDecisionRequestPropagatesCancellation()
    {
        using var server = new DecisionHttpServer();
        using var settings = new DecisionEnvironment(server.Endpoint);
        var backend = SuccessfulSheetListBackend();
        using var bridge = new Bridge(() => backend);
        using var cancellation = new CancellationTokenSource();

        var pending = ExcelDecisionTool.ExcelChoose(
            DecisionAction.Suggest, bridge, "session-1", "rename the summary sheet",
            cancellationToken: cancellation.Token);
        var request = await server.WaitForRequestAsync();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        request.Response.Close();
        Assert.Equal("sheet.list", Assert.Single(backend.Requests).Command);
    }

    [Fact]
    public async Task ExcelChoose_RunExecutesEachResolvedStepWithItsArgs()
    {
        using var server = new DecisionHttpServer();
        using var settings = new DecisionEnvironment(server.Endpoint);
        var responder = server.RespondAsync(HttpStatusCode.OK,
            """{"answers":{"q0":{"choice":"c0","confidence":0.97},"q1":{"choice":"c0","confidence":0.96}}}""");
        var backend = new Backend(request => Task.FromResult(new ServiceResponse
        {
            Success = true,
            Result = request.Command == "sheet.list"
                ? """{"success":true,"worksheets":[{"name":"Sales"},{"name":"Summary"}]}"""
                : """{"success":true,"oldName":"Sales","newName":"FY27"}"""
        }));
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Run, bridge, "session-1", "tidy the workbook",
            steps: CreateJsonSteps("""[{"text":"call the sales sheet something else","args":{"newName":"FY27"}}]"""),
            model: "override-model");

        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.IsError);
        Assert.Equal(["sheet.list", "sheet.rename"], backend.Requests.Select(request => request.Command));
        using (var renameArgs = JsonDocument.Parse(backend.Requests[1].Args!))
        {
            Assert.Equal("Sales", renameArgs.RootElement.GetProperty("oldName").GetString());
            Assert.Equal("FY27", renameArgs.RootElement.GetProperty("newName").GetString());
        }

        Assert.Contains("\"model\":\"override-model\"", server.RequestBody, StringComparison.Ordinal);
        Assert.Contains("sheet.rename: rename a sheet, e.g. call it or name it something else",
            server.RequestBody, StringComparison.Ordinal);
        Assert.DoesNotContain("FY27", server.RequestBody, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        var root = json.RootElement;
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("completed", root.GetProperty("outcome").GetString());
        Assert.Equal(1, root.GetProperty("completedSteps").GetInt32());
        var step = Assert.Single(root.GetProperty("steps").EnumerateArray());
        Assert.Equal("override-model", step.GetProperty("model").GetString());
        Assert.Equal("FY27", step.GetProperty("result").GetProperty("newName").GetString());
    }

    [Fact]
    public async Task ExcelChoose_AllowedValidatesEveryEntryAndConsentWithoutAcquiringBackend()
    {
        using var settings = new DecisionEnvironment("https://decision.invalid/");
        using var bridge = new Bridge(() => throw new InvalidOperationException("The backend must not be acquired."));
        var allowed = CreateJsonSteps("""
            [
              {"label":"inspect","action":"range.get-values","args":{"sheetName":"Orders","rangeAddress":"A1"}},
              {"label":"totals","action":"table.toggle-totals","args":{"tableName":"Orders","showTotals":true,"sessionId":"other"}}
            ]
            """);

        var mixed = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Run, bridge, "current", "inspect", steps: CreateSteps("delete"), allowed: allowed);
        var invalid = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Run, bridge, "current", "inspect", allowed: allowed);
        var denied = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Run, bridge, "current", "inspect", allowed: [allowed[0]]);

        AssertError(mixed, "cannot be combined");
        AssertError(invalid, "table.toggle-totals requires exactly");
        AssertError(denied, "cloud consent");

        static void AssertError(ModelContextProtocol.Protocol.CallToolResult result, string message)
        {
            Assert.True(result.IsError);
            var content = result.StructuredContent!.Value;
            Assert.Equal("InvalidInput", content.GetProperty("errorCategory").GetString());
            Assert.Contains(message, content.GetProperty("errorMessage").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ExcelChoose_RunRequiresOneToTwentyStepsBeforeAcquiringBackend()
    {
        using var settings = new DecisionEnvironment("http://127.0.0.1:1/decision/");
        using var bridge = new Bridge(() =>
            throw new InvalidOperationException("The backend must not be acquired."));

        foreach (var steps in new[] { null, CreateSteps(), CreateSteps(Enumerable.Repeat("step", 21).ToArray()) })
        {
            var result = await ExcelDecisionTool.ExcelChoose(
                DecisionAction.Run, bridge, "session-1", "tidy the workbook", steps: steps);

            Assert.True(result.IsError);
            using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
                Assert.Single(result.Content)).Text);
            Assert.Equal("InvalidInput", json.RootElement.GetProperty("errorCategory").GetString());
            Assert.Contains(steps is null ? "run requires steps" : "1-20",
                json.RootElement.GetProperty("errorMessage").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ExcelChoose_VerifyChecksTheExpectationAgainstTheWorksheetNames()
    {
        using var server = new DecisionHttpServer();
        using var settings = new DecisionEnvironment(server.Endpoint);
        var responder = server.RespondAsync(HttpStatusCode.OK, """{"answers":{"verified":{"noul":0.92}}}""");
        var backend = SuccessfulSheetListBackend("""{"success":true,"worksheets":[{"name":"Sales"},{"name":"Revenue"}]}""");
        using var bridge = new Bridge(() => backend);

        var result = await ExcelDecisionTool.ExcelChoose(
            DecisionAction.Verify, bridge, "session-1", expectation: "a sheet named Revenue exists");

        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.IsError);
        Assert.Equal("sheet.list", Assert.Single(backend.Requests).Command);
        Assert.Contains("a sheet named Revenue exists", server.RequestBody, StringComparison.Ordinal);
        Assert.Contains("Sales", server.RequestBody, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        var root = json.RootElement;
        Assert.Equal("verified", root.GetProperty("outcome").GetString());
        Assert.Equal(0.92, root.GetProperty("probability").GetDouble());
        Assert.Equal("mcp-test", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("timingsMs").GetProperty("total").GetInt64() >= 0);
    }

    [Fact]
    public async Task ExcelChoose_VerifyRequiresAnExpectationBeforeAcquiringBackend()
    {
        using var settings = new DecisionEnvironment("http://127.0.0.1:1/decision/");
        using var bridge = new Bridge(() =>
            throw new InvalidOperationException("The backend must not be acquired."));

        var result = await ExcelDecisionTool.ExcelChoose(DecisionAction.Verify, bridge, "session-1");

        Assert.True(result.IsError);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        Assert.Contains("expectation", json.RootElement.GetProperty("errorMessage").GetString(), StringComparison.Ordinal);
    }

    private static Backend SuccessfulSheetListBackend(string result = """{"success":true,"worksheets":[{"name":"Sales"}]}""") =>
        new(_ => Task.FromResult(new ServiceResponse
        {
            Success = true,
            Result = result
        }));

    private static JsonElement[] CreateSteps(params string[] steps) =>
        JsonSerializer.SerializeToElement(steps).EnumerateArray()
            .Select(step => step.Clone()).ToArray();

    private static JsonElement[] CreateJsonSteps(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray()
            .Select(step => step.Clone()).ToArray();
    }

    private sealed class Backend(Func<ServiceRequest, Task<ServiceResponse>> process) : IServiceBridgeBackend
    {
        internal List<ServiceRequest> Requests { get; } = [];

        public Task<ServiceResponse> ProcessAsync(ServiceRequest request)
        {
            Requests.Add(request);
            return process(request);
        }

        public void RevealSession(string sessionId)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class DecisionEnvironment : IDisposable
    {
        private readonly Dictionary<string, string?> _previous;

        internal DecisionEnvironment(string endpoint)
        {
            var settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["EXCELMCP_DECISIONS"] = "on",
                ["EXCELMCP_DECISION_ENDPOINT"] = endpoint,
                ["EXCELMCP_DECISION_MODEL"] = "mcp-test",
                ["EXCELMCP_DECISION_FORMAT"] = "systemone",
                ["EXCELMCP_DECISION_AUTH"] = "none"
            };
            _previous = settings.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
            foreach (var (name, value) in settings)
                Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose()
        {
            foreach (var (name, value) in _previous)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private sealed class DecisionHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task<HttpListenerContext> _request;

        internal DecisionHttpServer()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Endpoint = $"http://127.0.0.1:{port}/decision/";
            _listener.Prefixes.Add(Endpoint);
            _listener.Start();
            _request = _listener.GetContextAsync();
        }

        internal string Endpoint { get; }

        internal string? RequestBody { get; private set; }

        internal Task<HttpListenerContext> WaitForRequestAsync() =>
            _request.WaitAsync(TimeSpan.FromSeconds(5));

        internal async Task RespondAsync(HttpStatusCode statusCode, string? responseBody = null)
        {
            var context = await WaitForRequestAsync();
            using (var reader = new StreamReader(context.Request.InputStream))
                RequestBody = await reader.ReadToEndAsync();
            var body = Encoding.UTF8.GetBytes(responseBody ?? """{"error":"decision endpoint unavailable"}""");
            context.Response.StatusCode = (int)statusCode;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }

        public void Dispose()
        {
            _listener.Close();
        }
    }
}
