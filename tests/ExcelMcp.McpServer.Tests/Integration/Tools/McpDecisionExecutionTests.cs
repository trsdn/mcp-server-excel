using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Sbroenne.ExcelMcp.McpServer.Tests.Integration.Tools;

public sealed class ExcelRequiredFactAttribute : FactAttribute
{
    public ExcelRequiredFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || Type.GetTypeFromProgID("Excel.Application") is null)
            Skip = "Desktop Excel is not installed or registered.";
    }
}

[Collection("ProgramTransport")]
[Trait("Category", "Integration")]
[Trait("Speed", "Medium")]
[Trait("Layer", "McpServer")]
[Trait("Feature", "WorksheetDecisionExecution")]
[Trait("RequiresExcel", "true")]
public sealed class McpDecisionExecutionTests(McpProgramTransportFixture fixture)
    : IClassFixture<McpProgramTransportFixture>
{
    [ExcelRequiredFact]
    public async Task ExcelChoose_ExecutesSelectedDeleteAndRenameAndVerifiesWorkbookState()
    {
        using var endpoint = new FakeDecisionEndpoint();
        using var environment = new DecisionEnvironment(endpoint.Endpoint);
        var workbookPath = fixture.CreateTempPath("DecisionPlan", ".xlsx");
        string? sessionId = null;
        try
        {
            sessionId = await fixture.CreateWorkbookSessionAsync(workbookPath);
            AssertSuccess(await fixture.CallToolAsync("worksheet", new Dictionary<string, object?>
            {
                ["action"] = "rename",
                ["workbook_session_id"] = sessionId,
                ["old_name"] = "Sheet1",
                ["new_name"] = "KeepMe"
            }), "rename initial worksheet");
            await CreateWorksheetAsync(sessionId, "DeleteMe");
            await CreateWorksheetAsync(sessionId, "RenameMe");

            var decisionResponse = endpoint.RespondAsync();
            var chooseJson = await fixture.CallToolAsync("excel_choose", new Dictionary<string, object?>
            {
                ["action"] = "suggest",
                ["workbook_session_id"] = sessionId,
                ["goal"] = "Apply the requested worksheet plan",
                ["steps"] = new object[]
                {
                    new { text = "delete the obsolete tab", args = new { } },
                    new { text = "rename the summary tab", args = new { newName = "Revenue FY27" } }
                },
                ["execute"] = true
            }, TimeSpan.FromSeconds(90));
            await decisionResponse.WaitAsync(TimeSpan.FromSeconds(10));

            using (var decision = JsonDocument.Parse(chooseJson))
            {
                var root = decision.RootElement;
                Assert.True(root.GetProperty("success").GetBoolean(), chooseJson);
                Assert.Equal(17, root.GetProperty("inputTokens").GetInt32());
                Assert.Equal(6, root.GetProperty("outputTokens").GetInt32());
                var steps = root.GetProperty("steps").EnumerateArray().ToArray();
                Assert.Equal(2, steps.Length);
                Assert.True(steps[0].GetProperty("executed").GetBoolean());
                Assert.Equal("DeleteMe", steps[0].GetProperty("target").GetString());
                Assert.True(steps[0].GetProperty("result").GetProperty("success").GetBoolean());
                Assert.Equal(JsonValueKind.Null, steps[0].GetProperty("error").ValueKind);
                Assert.True(steps[1].GetProperty("executed").GetBoolean());
                Assert.Equal("RenameMe", steps[1].GetProperty("target").GetString());
                Assert.Equal("integration-test", steps[1].GetProperty("model").GetString());
                Assert.True(steps[1].GetProperty("result").GetProperty("success").GetBoolean());
            }

            Assert.Contains("delete the obsolete tab", endpoint.RequestBody ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("rename the summary tab", endpoint.RequestBody ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("Revenue FY27", endpoint.RequestBody ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("newName", endpoint.RequestBody ?? string.Empty, StringComparison.Ordinal);

            using var worksheets = JsonDocument.Parse(await fixture.CallToolAsync(
                "worksheet_read",
                new Dictionary<string, object?>
                {
                    ["action"] = "list",
                    ["workbook_session_id"] = sessionId
                }));
            Assert.True(worksheets.RootElement.GetProperty("success").GetBoolean());
            var names = worksheets.RootElement.GetProperty("worksheets").EnumerateArray()
                .Select(sheet => sheet.GetProperty("name").GetString()!)
                .ToArray();
            Assert.Equal(["KeepMe", "Revenue FY27"], names.Order(StringComparer.Ordinal));
        }
        finally
        {
            if (sessionId is not null)
                await fixture.CloseSessionAsync(sessionId, save: false);
            if (File.Exists(workbookPath))
                File.Delete(workbookPath);
        }
    }

    private static void AssertSuccess(string json, string operation)
    {
        using var result = JsonDocument.Parse(json);
        Assert.True(result.RootElement.GetProperty("success").GetBoolean(),
            $"{operation} failed: {json}");
    }

    private async Task CreateWorksheetAsync(string sessionId, string sheetName)
    {
        AssertSuccess(await fixture.CallToolAsync("worksheet", new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["workbook_session_id"] = sessionId,
            ["sheet_name"] = sheetName
        }), $"create worksheet {sheetName}");
    }

    private sealed class DecisionEnvironment : IDisposable
    {
        private readonly Dictionary<string, string?> _previous;
        private static readonly string[] Names =
        [
            "EXCELMCP_DECISIONS",
            "EXCELMCP_DECISION_ENDPOINT",
            "EXCELMCP_DECISION_FORMAT",
            "EXCELMCP_DECISION_MODEL",
            "EXCELMCP_DECISION_AUTH",
            "EXCELMCP_DECISION_ESCALATE"
        ];

        internal DecisionEnvironment(string endpoint)
        {
            _previous = Names.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
            Environment.SetEnvironmentVariable("EXCELMCP_DECISIONS", "on");
            Environment.SetEnvironmentVariable("EXCELMCP_DECISION_ENDPOINT", endpoint);
            Environment.SetEnvironmentVariable("EXCELMCP_DECISION_FORMAT", "systemone");
            Environment.SetEnvironmentVariable("EXCELMCP_DECISION_MODEL", "integration-test");
            Environment.SetEnvironmentVariable("EXCELMCP_DECISION_AUTH", "none");
            Environment.SetEnvironmentVariable("EXCELMCP_DECISION_ESCALATE", "none");
        }

        public void Dispose()
        {
            foreach (var (name, value) in _previous)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private sealed class FakeDecisionEndpoint : IDisposable
    {
        private readonly HttpListener _listener = new();

        internal FakeDecisionEndpoint()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Endpoint = $"http://127.0.0.1:{port}/x";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
        }

        internal string Endpoint { get; }
        internal string? RequestBody { get; private set; }

        internal async Task RespondAsync()
        {
            var context = await _listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(20));
            using (var reader = new StreamReader(context.Request.InputStream))
                RequestBody = await reader.ReadToEndAsync();

            var choices = new Dictionary<string, object>
            {
                ["q0"] = new { choice = FindChoice("q0", "DeleteMe"), confidence = 0.99 },
                ["q1"] = new { choice = FindChoice("q1", "sheet.delete"), confidence = 0.99 },
                ["q2"] = new { choice = FindChoice("q2", "RenameMe"), confidence = 0.99 },
                ["q3"] = new { choice = FindChoice("q3", "sheet.rename"), confidence = 0.99 }
            };
            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                answers = choices,
                usage = new { input_tokens = 17, output_tokens = 6 }
            }));
            context.Response.StatusCode = (int)HttpStatusCode.OK;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }

        private string FindChoice(string questionName, string label)
        {
            using var request = JsonDocument.Parse(RequestBody
                ?? throw new InvalidOperationException("The decision request body was not captured."));
            var criteria = request.RootElement.GetProperty("questions")
                .GetProperty(questionName).GetProperty("criteria");
            // Action criteria carry a description ("sheet.delete: delete or remove a sheet"); targets are bare names.
            return criteria.EnumerateObject()
                .Single(candidate => candidate.Value.GetString() is { } value
                    && (value == label || value.StartsWith(label + ": ", StringComparison.Ordinal)))
                .Name;
        }

        public void Dispose() => _listener.Close();
    }
}
