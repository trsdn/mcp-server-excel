using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalDecisions;
using Sbroenne.ExcelMcp.CLI.Infrastructure;
using Sbroenne.ExcelMcp.CLI.Telemetry;
using Sbroenne.ExcelMcp.Core.Models;
using Sbroenne.ExcelMcp.Service;
using Spectre.Console.Cli;

namespace Sbroenne.ExcelMcp.CLI.Commands;

internal sealed class ChooseCommand : AsyncCommand<ChooseCommand.Settings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.SessionId))
            return CliErrorOutput.WriteError("Session ID is required. Use --session <id>.");
        if (string.IsNullOrWhiteSpace(settings.Goal))
            return CliErrorOutput.WriteError("A goal is required. Use --goal <text>.");
        if (!double.IsFinite(settings.Threshold) || settings.Threshold is < 0.5 or > 1)
            return CliErrorOutput.WriteError("--threshold must be a finite number between 0.5 and 1.");

        IReadOnlyList<WorksheetDecisionPlanStep>? steps = null;
        if (settings.Steps is not null)
        {
            try
            {
                steps = WorksheetDecisionPlan.ParseJson(settings.Steps);
            }
            catch (ArgumentException ex)
            {
                return CliErrorOutput.WriteError(ex.Message);
            }
        }
        if (settings.Execute && steps is null)
            return CliErrorOutput.WriteError("--execute requires --steps.");

        using var overrides = LocalDecision.Override(settings.Model, settings.Account, settings.Escalate);
        var total = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            LocalDecision.EnsureEnabled(settings.AllowCloud, prefetch: true);
        }
        catch (InvalidOperationException ex)
        {
            return CliErrorOutput.WriteError(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return CliErrorOutput.WriteError(ex.Message);
        }

        using var client = await CliCommandRuntime.Current.ClientFactory.ConnectAsync(cancellationToken);
        var request = new ServiceRequest { Command = "sheet.list", SessionId = settings.SessionId };
        var response = await CliTelemetry.TrackCommandAsync(
            request, () => client.SendAsync(request, cancellationToken));
        if (!response.Success)
            return CliErrorOutput.WriteServiceError(response);
        if (string.IsNullOrWhiteSpace(response.Result))
            return CliErrorOutput.WriteError("Service returned an invalid worksheet list response.", "InvalidResponse");

        var worksheetOutcome = CliResultOutput.Read(response, request.Command);
        if (!worksheetOutcome.Success)
            return CliResultOutput.Write(worksheetOutcome, "choose");

        WorksheetListResult? sheetList;
        try
        {
            sheetList = ServiceProtocol.Deserialize<WorksheetListResult>(response.Result);
        }
        catch (JsonException ex)
        {
            return CliErrorOutput.WriteException(ex, "InvalidResponse");
        }
        if (sheetList is null)
            return CliErrorOutput.WriteError("Service returned an invalid worksheet list response.", "InvalidResponse");

        IReadOnlyDictionary<string, string> targets;
        try
        {
            targets = WorksheetDecisionCandidates.CreateTargets(
                sheetList.Worksheets.Select(sheet => sheet.Name));
        }
        catch (ArgumentException ex)
        {
            return CliErrorOutput.WriteError(ex.Message);
        }

        string result;
        var collectMs = total.ElapsedMilliseconds;
        try
        {
            if (steps is null)
            {
                var decision = await LocalDecision.ChooseAsync(
                    settings.Goal,
                    "sheet",
                    targets,
                    WorksheetDecisionCandidates.Actions,
                    settings.AllowCloud,
                    settings.Threshold,
                    WorksheetDecisionCandidates.DecisionActionDescriptions,
                    cancellationToken);
                var decideMs = total.ElapsedMilliseconds - collectMs;
                result = JsonSerializer.Serialize(new
                {
                    success = true,
                    outcome = decision.Outcome,
                    target = decision.Target,
                    action = decision.Action,
                    targetConfidence = decision.TargetConfidence,
                    actionConfidence = decision.ActionConfidence,
                    model = decision.Model,
                    decisionMs = decision.DecisionMs,
                    escalated = decision.Escalated,
                    inputTokens = decision.InputTokens,
                    outputTokens = decision.OutputTokens,
                    timingsMs = new { collect = collectMs, decide = decideMs, total = total.ElapsedMilliseconds }
                }, ServiceProtocol.JsonOptions);
            }
            else
            {
                var plan = await LocalDecision.ChoosePlanAsync(
                    settings.Goal,
                    "sheet",
                    targets,
                    WorksheetDecisionCandidates.Actions,
                    steps.Select(step => step.Text).ToArray(),
                    settings.AllowCloud,
                    settings.Threshold,
                    WorksheetDecisionCandidates.DecisionActionDescriptions,
                    cancellationToken);
                var decideMs = total.ElapsedMilliseconds - collectMs;
                var executions = settings.Execute
                    ? await ExecutePlanAsync(plan.Steps, steps, settings.SessionId, client, cancellationToken)
                    : plan.Steps.Select(_ => StepExecution.NotRun).ToArray();
                var timings = new JsonObject { ["collect"] = collectMs, ["decide"] = decideMs };
                if (settings.Execute)
                    timings["execute"] = total.ElapsedMilliseconds - collectMs - decideMs;
                timings["total"] = total.ElapsedMilliseconds;
                var failure = executions.FirstOrDefault(execution => execution.Failed);
                var payload = new JsonObject
                {
                    ["success"] = failure is null,
                    ["outcome"] = plan.Outcome,
                    ["steps"] = CreatePlanSteps(plan.Steps, executions),
                    ["model"] = plan.Model,
                    ["decisionMs"] = plan.DecisionMs,
                    ["escalations"] = plan.Escalations,
                    ["inputTokens"] = plan.InputTokens,
                    ["outputTokens"] = plan.OutputTokens,
                    ["timingsMs"] = timings
                };
                if (failure is not null)
                {
                    payload["errorMessage"] = failure.Error;
                    payload["errorCategory"] = failure.ErrorCategory;
                    payload["partialState"] = new JsonObject
                    {
                        ["outcome"] = executions.Any(execution => execution.Executed)
                            ? "partial"
                            : "notExecuted",
                        ["steps"] = CreatePlanSteps(plan.Steps, executions)
                    };
                }
                result = payload.ToJsonString(ServiceProtocol.JsonOptions);
            }
        }
        catch (HttpRequestException ex)
        {
            return CliErrorOutput.WriteException(ex, "Connectivity");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return CliErrorOutput.WriteException(ex, "Timeout");
        }
        catch (TimeoutException ex)
        {
            return CliErrorOutput.WriteException(ex, "Timeout");
        }

        return CliResultOutput.WriteJson(result, "choose");
    }

    private static async Task<StepExecution[]> ExecutePlanAsync(
        IReadOnlyList<LocalDecisions.PlanStep> plan,
        IReadOnlyList<WorksheetDecisionPlanStep> inputs,
        string sessionId,
        ICliRequestClient client,
        CancellationToken cancellationToken)
    {
        var executions = Enumerable.Repeat(StepExecution.NotRun, plan.Count).ToArray();
        var renamedSheets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var validationFailed = false;

        for (var index = 0; index < plan.Count; index++)
        {
            if (plan[index].Outcome != "selected")
                continue;

            try
            {
                WorksheetDecisionPlan.ValidateArguments(plan[index], inputs[index]);
            }
            catch (ArgumentException ex)
            {
                executions[index] = new StepExecution(false, null, ex.Message, "InvalidInput", true);
                validationFailed = true;
            }
        }

        if (validationFailed)
            return executions;

        var unresolvedIndex = -1;
        for (var index = 0; index < plan.Count; index++)
        {
            if (plan[index].Outcome != "selected")
            {
                unresolvedIndex = index;
                break;
            }
        }
        if (unresolvedIndex >= 0)
        {
            var unresolved = plan[unresolvedIndex];
            var message = $"Plan execution needs every step resolved; step {unresolved.Step} {unresolved.Outcome}.";
            executions[unresolvedIndex] = new StepExecution(
                false, null, message, "DecisionAbstained", true);
            return executions;
        }

        var failed = false;
        for (var index = 0; index < plan.Count; index++)
        {
            var step = plan[index];
            if (failed)
            {
                executions[index] = new StepExecution(
                    false, null, "Not run because an earlier step failed.", null, false);
                continue;
            }

            ServiceRequest request;
            try
            {
                request = WorksheetDecisionPlan.CreateRequest(step, inputs[index], sessionId, renamedSheets);
            }
            catch (ArgumentException ex)
            {
                executions[index] = new StepExecution(false, null, ex.Message, "InvalidInput", true);
                failed = true;
                continue;
            }

            try
            {
                var response = await CliTelemetry.TrackCommandAsync(
                    request, () => client.SendAsync(request, cancellationToken));
                var outcome = CliResultOutput.Read(response, request.Command);
                var result = ReadJsonResult(response.Result);
                if (!outcome.Success)
                {
                    executions[index] = new StepExecution(
                        true,
                        result,
                        outcome.Error?["message"]?.GetValue<string>() ?? "The worksheet action failed.",
                        outcome.Error?["category"]?.GetValue<string>() ?? "OperationFailed",
                        true);
                    failed = true;
                    continue;
                }

                WorksheetDecisionPlan.RecordSuccessfulRename(step, inputs[index], renamedSheets);
                executions[index] = new StepExecution(true, result, null, null, false);
            }
            catch (HttpRequestException ex)
            {
                executions[index] = new StepExecution(true, null, ex.Message, "Connectivity", true);
                failed = true;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                executions[index] = new StepExecution(true, null, ex.Message, "Timeout", true);
                failed = true;
            }
            catch (TimeoutException ex)
            {
                executions[index] = new StepExecution(true, null, ex.Message, "Timeout", true);
                failed = true;
            }
            catch (IOException ex)
            {
                executions[index] = new StepExecution(true, null, ex.Message, "Connectivity", true);
                failed = true;
            }
            catch (JsonException ex)
            {
                executions[index] = new StepExecution(true, null, ex.Message, "InvalidResponse", true);
                failed = true;
            }
        }

        return executions;
    }

    private static JsonElement? ReadJsonResult(string? json)
    {
        if (json is null)
            return null;

        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static JsonArray CreatePlanSteps(
        IReadOnlyList<LocalDecisions.PlanStep> plan,
        IReadOnlyList<StepExecution> executions)
    {
        var steps = new JsonArray();
        for (var index = 0; index < plan.Count; index++)
        {
            var step = plan[index];
            var execution = executions[index];
            var item = JsonSerializer.SerializeToNode(new
            {
                step = step.Step,
                text = step.Text,
                outcome = step.Outcome,
                target = step.Target,
                action = step.Action,
                targetConfidence = step.TargetConfidence,
                actionConfidence = step.ActionConfidence,
                model = step.Model
            }, ServiceProtocol.JsonOptions)!.AsObject();
            item["executed"] = execution.Executed;
            item["result"] = execution.Result is { } result
                ? JsonNode.Parse(result.GetRawText())
                : null;
            item["error"] = execution.Error;
            steps.Add(item);
        }

        return steps;
    }

    private sealed record StepExecution(
        bool Executed,
        JsonElement? Result,
        string? Error,
        string? ErrorCategory,
        bool Failed)
    {
        internal static StepExecution NotRun { get; } = new(false, null, null, null, false);
    }

    internal sealed class Settings : CommandSettings
    {
        [CommandOption("-s|--session <SESSION>")]
        [Description("Workbook session ID to inspect")]
        public string SessionId { get; init; } = string.Empty;

        [CommandOption("--goal <GOAL>")]
        [Description("Desired worksheet outcome")]
        public string Goal { get; init; } = string.Empty;

        [CommandOption("--allow-cloud")]
        [Description("Allow cloud inference, sending the goal, worksheet names, actions and optional steps")]
        public bool AllowCloud { get; init; }

        [CommandOption("--threshold <THRESHOLD>")]
        [Description("Minimum decision confidence from 0.5 to 1 (default: 0.75)")]
        public double Threshold { get; init; } = 0.75;

        [CommandOption("--steps <JSON>")]
        [Description("Optional JSON array of 1-10 strings or {text,args} objects; only step text is sent to the model")]
        public string? Steps { get; init; }

        [CommandOption("--execute")]
        [Description("Execute selected steps in order after the decision; requires --steps")]
        public bool Execute { get; init; }

        [CommandOption("--model <MODEL>")]
        [Description("Decision model for this call only: a preset (ms11, luna) or a model ID")]
        public string? Model { get; init; }

        [CommandOption("--account <LOGIN>")]
        [Description("GitHub login whose gh token authenticates this call (gh authentication only)")]
        public string? Account { get; init; }

        [CommandOption("--escalate <MODEL>")]
        [Description("Escalation for this call only: auto, luna, ms11, none, or a model ID")]
        public string? Escalate { get; init; }
    }
}
