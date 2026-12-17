using System.IO.Pipelines;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Sbroenne.ExcelMcp.ComInterop;
using Sbroenne.ExcelMcp.ComInterop.Session;
using Sbroenne.ExcelMcp.McpServer.ServiceBridge;
using Sbroenne.ExcelMcp.Service;
using Sbroenne.ExcelMcp.Tests.Shared;
using Xunit;
using Xunit.Abstractions;
using Excel = Microsoft.Office.Interop.Excel;

namespace Sbroenne.ExcelMcp.McpServer.Tests.Integration.Tools;

[Collection("ProgramTransport")]
[Trait("Category", "Integration")]
[Trait("Speed", "Medium")]
[Trait("Layer", "McpServer")]
[Trait("Feature", "SessionLifetime")]
[Trait("RequiresExcel", "true")]
public sealed class McpSessionLifetimeTests(ITestOutputHelper output) : IDisposable
{
    private readonly TestRunExcelLeftoverCheck _readers = new();

    public void Dispose()
    {
        // Opening an existing file can leave Office draining after Quit. Verify the
        // actual reader exit here, including readers in a separate worker process.
        using (_readers)
        {
            Assert.Empty(_readers.FindRemaining(ProcessTerminationPolicy.NormalGraceTimeout));
        }
    }

    [Fact]
    public async Task CancelledStartup_ShutdownLeavesPendingWorkbookAndReportsIt()
    {
        var path = Path.Join(Path.GetTempPath(), $"mcp-pending-startup-{Guid.NewGuid():N}.xlsx");
        using var cancellation = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new ObservedBackend { ObserveCreation = true };
        var bridge = new ServiceBridge.ServiceBridge(() => backend);
        ExcelBatch.AfterWorkbookOpenHookForTests = (_, workbook) =>
        {
            Excel.Sheets? sheets = null;
            Excel.Worksheet? sheet = null;
            Excel.Range? cell = null;
            try
            {
                sheets = ((Excel.Workbook)workbook).Worksheets;
                sheet = (Excel.Worksheet)sheets[1];
                cell = sheet.Range["A1"];
                cell.Value2 = "Retained during cancelled startup";
            }
            finally
            {
                ComUtilities.Release(ref cell);
                ComUtilities.Release(ref sheet);
                ComUtilities.Release(ref sheets);
            }
            entered.SetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
        };
        ExcelProcessIdentity? identity = null;
        var failure = await Record.ExceptionAsync(async () =>
        {
            var creation = bridge.SendAsync("session.create", args: new { filePath = path },
                cancellationToken: cancellation.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var pending = Assert.Single(backend.SessionManager.GetActiveSessions());
            var batch = Assert.IsType<ExcelBatch>(backend.SessionManager.GetSession(pending.SessionId));
            identity = Assert.Single(SessionManager.GetTrackedExcelProcesses(),
                candidate => candidate.ProcessId == batch.ExcelProcessId);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
            bridge.Dispose();
            Assert.Contains($"Excel process {batch.ExcelProcessId}", backend.ShutdownReport, StringComparison.Ordinal);
            Assert.Same(batch, backend.SessionManager.GetSession(pending.SessionId));
            Assert.True(OwnedProcessGuard.MatchesLiveProcess(identity.Value));
            Assert.Equal(path, Assert.Single(backend.SessionManager.GetActiveSessions()).FilePath);
            ExcelBatch.AfterWorkbookOpenHookForTests = null;
            release.Set();
            var completed = await backend.Finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(completed.Success, completed.ErrorMessage);
            Assert.Equal(pending.SessionId, await backend.Revealed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(SpinWait.SpinUntil(
                () => batch.GetRefreshState() == WorkbookRefreshState.Ready,
                TimeSpan.FromSeconds(10)));
            // The stopped service refuses requests; the agent saves the handed-over workbook in Excel itself.
            batch.Execute((context, _) => context.Book.Save());
            backend.SessionManager.Dispose();
            Assert.Equal(0, backend.SessionManager.ActiveSessionCount);
            Assert.True(SpinWait.SpinUntil(
                () => OwnedProcessGuard.TryConfirmExited(identity.Value),
                TimeSpan.FromSeconds(15)));

            using var reader = new ExcelMcpService();
            var opened = await reader.ProcessAsync(new ServiceRequest
            {
                Command = "session.open",
                Args = JsonSerializer.Serialize(new { filePath = path }, ServiceProtocol.JsonOptions)
            });
            Assert.True(opened.Success, opened.ErrorMessage);
            using var session = JsonDocument.Parse(opened.Result!);
            var readerId = session.RootElement.GetProperty("sessionId").GetString()!;
            _readers.Record(Assert.IsType<ExcelProcessIdentity>(reader.SessionManager.GetSessionProcessIdentity(readerId)));
            var values = await reader.ProcessAsync(new ServiceRequest
            {
                Command = "range.get-values",
                SessionId = readerId,
                Args = """{"sheetName":"Sheet1","rangeAddress":"A1"}"""
            });
            Assert.True(values.Success, values.ErrorMessage);
            using var contents = JsonDocument.Parse(values.Result!);
            Assert.Equal("Retained during cancelled startup",
                contents.RootElement.GetProperty("values")[0][0].GetString());
        });
        release.Set();
        ExcelBatch.AfterWorkbookOpenHookForTests = null;
        var cleanup = await Record.ExceptionAsync(async () =>
        {
            await backend.Finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
            foreach (var sessionId in backend.SessionManager.ActiveSessionIds)
                backend.SessionManager.CloseSession(sessionId, save: false);
            bridge.Dispose();
            if (identity is { } owned)
                Assert.True(SpinWait.SpinUntil(
                    () => OwnedProcessGuard.TryConfirmExited(owned),
                    TimeSpan.FromSeconds(15)));
            File.Delete(path);
        });
        var failures = new[] { failure, cleanup }.OfType<Exception>().ToArray();
        if (failures.Length > 0)
            throw new AggregateException("Cancelled MCP startup or retained teardown failed.", failures);
    }

    [Fact]
    public async Task CancelledCreation_RetainsLateWorkbookWithoutClosingOtherSession()
    {
        var firstPath = Path.Combine(Path.GetTempPath(), $"mcp-survivor-{Guid.NewGuid():N}.xlsx");
        var secondPath = Path.Combine(Path.GetTempPath(), $"mcp-cancelled-{Guid.NewGuid():N}.xlsx");
        using var shutdown = new CancellationTokenSource();
        using var cancellation = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new Pipe();
        var outputPipe = new Pipe();
        var backend = new ObservedBackend();
        var host = await ProgramTransportTestHost.StartAsync(
            input, outputPipe, shutdown.Token, "CreationCancellationClient", () => backend);
        try
        {
            var first = await CallAsync(host.Client, "file", new() { ["action"] = "create", ["file_path"] = firstPath });
            var firstId = first.GetProperty("workbook_session_id").GetString()!;
            await CallAsync(host.Client, "range", new()
            {
                ["action"] = "set-values",
                ["workbook_session_id"] = firstId,
                ["sheet_name"] = "Sheet1",
                ["range_address"] = "A1",
                ["values"] = new object[][] { ["keep"] }
            });
            backend.ObserveCreation = true;
            ExcelBatch.AfterWorkbookOpenHookForTests = (_, _) =>
            {
                entered.SetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
            };
            var request = new JsonRpcRequest
            {
                Id = new RequestId("cancelled-creation"),
                Method = RequestMethods.ToolsCall,
                Params = JsonSerializer.SerializeToNode(new
                {
                    name = "file",
                    arguments = new { action = "create", file_path = secondPath }
                })
            };
            var creation = host.Client.SendRequestAsync(request, cancellation.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
            // Cancelling a client's local wait does not prove it sent the protocol notification.
            await host.Client.SendMessageAsync(new JsonRpcNotification
            {
                Method = NotificationMethods.CancelledNotification,
                Params = JsonSerializer.SerializeToNode(new { requestId = "cancelled-creation" })
            });
            await host.Client.ListToolsAsync();
            release.Set();
            var completed = await backend.Finished.Task.WaitAsync(TimeSpan.FromSeconds(150));
            Assert.True(completed.Success, completed.ErrorMessage);
            var retainedId = await backend.Revealed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotEqual(firstId, retainedId);

            var sessions = await CallAsync(host.Client, "file_read", new() { ["action"] = "list" });
            var entries = sessions.GetProperty("sessions").EnumerateArray().ToArray();
            Assert.Equal(2, entries.Length);
            Assert.Contains(entries, session => session.GetProperty("workbook_session_id").GetString() == firstId);
            Assert.True(Assert.Single(entries, session =>
                session.GetProperty("workbook_session_id").GetString() == retainedId)
                .GetProperty("isExcelVisible").GetBoolean());
            var values = await CallAsync(host.Client, "range_read", new()
            {
                ["action"] = "get-values",
                ["workbook_session_id"] = firstId,
                ["sheet_name"] = "Sheet1",
                ["range_address"] = "A1"
            });
            Assert.Equal("keep", values.GetProperty("values")[0][0].GetString());
        }
        finally
        {
            release.Set();
            ExcelBatch.AfterWorkbookOpenHookForTests = null;
            foreach (var session in backend.SessionManager.GetActiveSessions()
                .Where(session => session.FilePath == firstPath || session.FilePath == secondPath))
                backend.SessionManager.CloseSession(session.SessionId, save: false);
            await ProgramTransportTestHost.StopAsync(host.Client, input, outputPipe, host.ServerTask, output, shutdown);
            File.Delete(firstPath);
            File.Delete(secondPath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_HandsOverUnsavedChangesUnlessExplicitCloseDiscardsThem(bool discard)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mcp-persistence-{Guid.NewGuid():N}.xlsx");
        try
        {
            await CheckPersistenceAsync(path, discard);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private async Task CheckPersistenceAsync(string path, bool discard)
    {
        using var shutdown = new CancellationTokenSource();
        var input = new Pipe();
        var outputPipe = new Pipe();
        var host = await ProgramTransportTestHost.StartAsync(input, outputPipe, shutdown.Token, "PersistenceWriter");
        try
        {
            var created = await CallAsync(host.Client, "file", new() { ["action"] = "create", ["file_path"] = path });
            var id = created.GetProperty("workbook_session_id").GetString()!;
            await CallAsync(host.Client, "range", new()
            {
                ["action"] = "set-values",
                ["workbook_session_id"] = id,
                ["sheet_name"] = "Sheet1",
                ["range_address"] = "A1",
                ["values"] = new object[][] { ["saved-on-shutdown"] }
            });
            if (discard)
                await CallAsync(host.Client, "file", new() { ["action"] = "close", ["workbook_session_id"] = id, ["save"] = false });
        }
        finally
        {
            await ProgramTransportTestHost.StopAsync(host.Client, input, outputPipe, host.ServerTask, output, shutdown);
        }

        // Shutdown hands the unsaved workbook over in a visible Excel. Attaching and closing it later
        // leaves that Excel running, so keep a reference to quit exactly this instance afterwards.
        var handedOver = discard ? null : HandedOverExcel(path);
        try
        {
            await ReadPersistedAsync(path, discard);
        }
        finally
        {
            QuitIfEmpty(handedOver);
        }
    }

    private static Excel.Application HandedOverExcel(string path)
    {
        Excel.Workbook? workbook = null;
        try
        {
            workbook = (Excel.Workbook)System.Runtime.InteropServices.Marshal.BindToMoniker(path);
            return workbook.Application;
        }
        finally
        {
            ComUtilities.Release(ref workbook);
        }
    }

    private void QuitIfEmpty(Excel.Application? application)
    {
        if (application is null)
            return;
        Excel.Workbooks? workbooks = null;
        try
        {
            workbooks = application.Workbooks;
            if (workbooks.Count == 0)
                application.Quit();
            else
                output.WriteLine($"Handed-over Excel still has {workbooks.Count} workbook(s); left running.");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Excel already exited.
        }
        finally
        {
            ComUtilities.Release(ref workbooks);
            ComUtilities.Release(ref application);
        }
    }

    private async Task ReadPersistedAsync(string path, bool discard)
    {
        using var readerShutdown = new CancellationTokenSource();
        var readerInput = new Pipe();
        var readerOutput = new Pipe();
        using var controller = ProgramTransportTestHost.CreateController();
        var reader = await ProgramTransportTestHost.StartAsync(readerInput, readerOutput, readerShutdown.Token,
            "PersistenceReader", () => new ExcelControllerBackend(controller));
        string? attachedId = null;
        try
        {
            if (!discard)
            {
                var discovery = await CallAsync(reader.Client, "file_read", new() { ["action"] = "discover" });
                var selected = Assert.Single(discovery.GetProperty("workbooks").EnumerateArray(),
                    workbook => workbook.GetProperty("location").GetString() == path);
                var attached = await CallAsync(reader.Client, "file", new()
                {
                    ["action"] = "attach",
                    ["open_workbook_id"] = selected.GetProperty("workbookId").GetString()
                });
                attachedId = attached.GetProperty("workbook_session_id").GetString();
                var retained = await CallAsync(reader.Client, "range_read", new()
                {
                    ["action"] = "get-values",
                    ["workbook_session_id"] = attachedId,
                    ["sheet_name"] = "Sheet1",
                    ["range_address"] = "A1"
                });
                Assert.Equal("saved-on-shutdown", retained.GetProperty("values")[0][0].GetString());
                await CallAsync(reader.Client, "file", new()
                {
                    ["action"] = "close",
                    ["workbook_session_id"] = attachedId,
                    ["save"] = false
                });
                attachedId = null;
            }
            var opened = await CallAsync(reader.Client, "file", new() { ["action"] = "open", ["file_path"] = path });
            _readers.Record(Assert.Single(controller.ExcelProcesses));
            var values = await CallAsync(reader.Client, "range_read", new()
            {
                ["action"] = "get-values",
                ["workbook_session_id"] = opened.GetProperty("workbook_session_id").GetString(),
                ["sheet_name"] = "Sheet1",
                ["range_address"] = "A1"
            });
            Assert.Equal(JsonValueKind.Null, values.GetProperty("values")[0][0].ValueKind);
        }
        finally
        {
            if (attachedId is not null)
                await CallAsync(reader.Client, "file", new()
                {
                    ["action"] = "close",
                    ["workbook_session_id"] = attachedId,
                    ["save"] = false
                });
            await ProgramTransportTestHost.StopAsync(reader.Client, readerInput, readerOutput, reader.ServerTask, output, readerShutdown);
        }
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args);
        Assert.NotEqual(true, result.IsError);
        Assert.NotNull(result.StructuredContent);
        Assert.True(result.StructuredContent.Value.GetProperty("success").GetBoolean());
        return result.StructuredContent.Value;
    }

    private sealed class ObservedBackend : IServiceBridgeBackend
    {
        private readonly ExcelMcpService _service = new();
        internal SessionManager SessionManager => _service.SessionManager;
        internal bool ObserveCreation { get; set; }
        internal TaskCompletionSource<ServiceResponse> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string> Revealed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? ShutdownReport { get; private set; }

        public string? RequestShutdown() => ShutdownReport = _service.RequestShutdown();

        public async Task<ServiceResponse> ProcessAsync(ServiceRequest request)
        {
            var observe = ObserveCreation && request.Command == "session.create";
            var response = await _service.ProcessAsync(request);
            if (observe)
                Finished.TrySetResult(response);
            return response;
        }

        public void RevealSession(string sessionId)
        {
            _service.SessionManager.RevealForRecovery(sessionId, waitExpired: true);
            Revealed.TrySetResult(sessionId);
        }

        public void Dispose() => _service.Dispose();
    }
}
