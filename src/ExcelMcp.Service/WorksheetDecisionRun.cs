using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalDecisions;
using Sbroenne.ExcelMcp.Core.Models;
using Sbroenne.ExcelMcp.Generated;

namespace Sbroenne.ExcelMcp.Service;

/// <summary>
/// Run and verify wiring shared by the CLI and the MCP server: observations are the worksheet candidates that
/// choose uses, and each run step executes exactly like one choose --execute step.
/// </summary>
internal sealed class WorksheetDecisionRun(
    string sessionId,
    Func<ServiceRequest, CancellationToken, Task<ServiceResponse>> send)
{
    internal const string RunKind = "worksheet";
    internal const string VerifyKind = "workbook";
    internal const string InvalidListMessage = "Service returned an invalid worksheet list response.";

    private IReadOnlyList<string>? _knownNames;

    /// <summary>The worksheet list failure that stopped the last observation, if any.</summary>
    internal ResultJson? ListFailure { get; private set; }

    /// <summary>Error category of the most recent failed run step.</summary>
    internal string? StepFailureCategory { get; private set; }

    internal static IReadOnlyList<RunStepInput> CreateRunSteps(
        IEnumerable<string>? texts,
        IReadOnlyList<WorksheetDecisionPlanStep>? jsonSteps)
    {
        var steps = new List<RunStepInput>();
        foreach (var text in texts ?? [])
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 200)
                throw new ArgumentException(StepCountError);
            steps.Add(new RunStepInput(text));
        }

        foreach (var step in jsonSteps ?? [])
            steps.Add(new RunStepInput(step.Text,
                step.Args.Count > 0 ? JsonSerializer.SerializeToElement(step.Args) : null));

        if (steps.Count is < 1 or > LocalDecision.MaxRunSteps)
            throw new ArgumentException(StepCountError);
        return steps;
    }

    private static string StepCountError =>
        $"Use 1-{LocalDecision.MaxRunSteps} run steps of 1-200 characters (--step texts plus --steps-json items).";

    internal static string ObservedState(IEnumerable<string> names) =>
        JsonSerializer.Serialize(new { worksheets = WorksheetDecisionCandidates.CreateTargets(names).Keys });

    internal Task<RunResult> RunAsync(
        string goal,
        IReadOnlyList<RunStepInput> steps,
        bool allowCloud,
        double threshold,
        CancellationToken cancellationToken) =>
        LocalDecision.RunAsync(
            goal,
            RunKind,
            steps,
            ObserveAsync,
            (step, target, action, ct) => ActAsync(steps, step, target, action, ct),
            allowCloud,
            threshold,
            WorksheetDecisionCandidates.DecisionActionDescriptions,
            cancellationToken);

    internal async Task<(VerifyResult Result, long CollectMs, long TotalMs)> VerifyAsync(
        string expectation,
        bool allowCloud,
        double threshold,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectation);
        if (expectation.Length > 500)
            throw new ArgumentException("Use an expectation of at most 500 characters.");
        var timer = Stopwatch.StartNew();
        var names = await ListOrThrowAsync(cancellationToken);
        var state = ObservedState(names);
        var collectMs = timer.ElapsedMilliseconds;
        var result = await LocalDecision.VerifyAsync(
            expectation, VerifyKind, state, allowCloud, threshold, cancellationToken);
        return (result, collectMs, timer.ElapsedMilliseconds);
    }

    internal static string SerializeRun(RunResult result, string? failureCategory)
    {
        var payload = new JsonObject { ["success"] = result.Outcome != "failed" };
        foreach (var (name, value) in JsonSerializer.SerializeToNode(result, ServiceProtocol.JsonOptions)!.AsObject())
            payload[name] = value?.DeepClone();
        if (result.Outcome == "failed")
        {
            payload["errorMessage"] = (result.Steps.Count > 0 ? result.Steps[^1].Error : null) ?? "A run step failed.";
            payload["errorCategory"] = failureCategory ?? "OperationFailed";
            payload["partialState"] = new JsonObject
            {
                ["outcome"] = result.CompletedSteps > 0 ? "partial" : "notExecuted",
                ["completedSteps"] = result.CompletedSteps
            };
        }

        return payload.ToJsonString(ServiceProtocol.JsonOptions);
    }

    internal static string SerializeVerify(VerifyResult result, long collectMs, long totalMs) =>
        JsonSerializer.Serialize(new
        {
            success = true,
            outcome = result.Outcome,
            expectation = result.Expectation,
            probability = result.Probability,
            threshold = result.Threshold,
            model = result.Model,
            decisionMs = result.DecisionMs,
            escalated = result.Escalated,
            inputTokens = result.InputTokens,
            outputTokens = result.OutputTokens,
            timingsMs = new { collect = collectMs, decide = result.DecisionMs, total = totalMs }
        }, ServiceProtocol.JsonOptions);

    private async Task<RunObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        var names = _knownNames ?? await ListOrThrowAsync(cancellationToken);
        _knownNames = null;
        var targets = WorksheetDecisionCandidates.CreateTargets(names);
        return new RunObservation(targets, WorksheetDecisionCandidates.Actions, string.Join('\n', targets.Keys));
    }

    private async Task<object?> ActAsync(
        IReadOnlyList<RunStepInput> steps,
        RunStepInput step,
        string target,
        string action,
        CancellationToken cancellationToken)
    {
        var number = 1;
        while (number <= steps.Count && !ReferenceEquals(steps[number - 1], step))
            number++;

        StepFailureCategory = "InvalidInput";
        var request = WorksheetDecisionPlan.CreateRequest(
            new PlanStep(number, step.Text, "selected", target, action, null, null),
            ToPlanStep(step),
            sessionId,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        StepFailureCategory = "Connectivity";
        ServiceResponse response;
        try
        {
            response = await send(request, cancellationToken);
        }
        catch (TimeoutException)
        {
            StepFailureCategory = "Timeout";
            throw;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            StepFailureCategory = "Timeout";
            throw;
        }

        StepFailureCategory = "InvalidResponse";
        var outcome = Read(response, request.Command);
        if (!outcome.Success)
        {
            StepFailureCategory = outcome.Error?["category"]?.GetValue<string>() ?? "OperationFailed";
            var message = outcome.Error?["message"]?.GetValue<string>() ?? "The worksheet action failed.";
            var (names, _) = await ListAsync(cancellationToken);
            if (names is not null && !names.Contains(target, StringComparer.OrdinalIgnoreCase))
            {
                _knownNames = names;
                StepFailureCategory = "NotFound";
                throw new StaleTargetException($"Worksheet '{target}' no longer exists. {message}");
            }

            throw new InvalidOperationException(message);
        }

        StepFailureCategory = null;
        if (response.Result is null)
            return null;
        using var document = JsonDocument.Parse(response.Result);
        return document.RootElement.Clone();
    }

    private static WorksheetDecisionPlanStep ToPlanStep(RunStepInput step)
    {
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        if (step.Args is { ValueKind: JsonValueKind.Object } values)
        {
            foreach (var argument in values.EnumerateObject())
                args[argument.Name] = argument.Value.GetString()!;
        }

        return new WorksheetDecisionPlanStep(step.Text, args);
    }

    private async Task<IReadOnlyList<string>> ListOrThrowAsync(CancellationToken cancellationToken)
    {
        var (names, failure) = await ListAsync(cancellationToken);
        if (names is not null)
            return names;
        ListFailure = failure;
        throw new InvalidOperationException(
            failure!.Error?["message"]?.GetValue<string>() ?? InvalidListMessage);
    }

    private async Task<(IReadOnlyList<string>? Names, ResultJson? Failure)> ListAsync(CancellationToken cancellationToken)
    {
        var request = new ServiceRequest { Command = "sheet.list", SessionId = sessionId };
        var response = await send(request, cancellationToken);
        if (response.Success && string.IsNullOrWhiteSpace(response.Result))
            return (null, InvalidList());
        var outcome = Read(response, request.Command);
        if (!outcome.Success)
            return (null, outcome);
        try
        {
            var list = ServiceProtocol.Deserialize<WorksheetListResult>(response.Result!);
            return list is null ? (null, InvalidList()) : (list.Worksheets.Select(sheet => sheet.Name).ToArray(), null);
        }
        catch (JsonException)
        {
            return (null, InvalidList());
        }

        static ResultJson InvalidList() => ResultJson.Read(null, "sheet.list", delivered: false,
            message: InvalidListMessage, category: "InvalidResponse");
    }

    private static ResultJson Read(ServiceResponse response, string command) =>
        ResultJson.Read(response.Result, command, response.Success, response.ErrorMessage,
            response.ErrorCategory, response.SessionId, response.ExceptionType, response.HResult,
            response.InnerError, response.PartialState, ServiceRegistry.GetResultContract(command));
}
