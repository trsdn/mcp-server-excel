using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LocalDecisions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sbroenne.ExcelMcp.Core.Attributes;
using Sbroenne.ExcelMcp.Core.Models;
using Sbroenne.ExcelMcp.Service;

namespace Sbroenne.ExcelMcp.McpServer.Tools;

[JsonConverter(typeof(JsonStringEnumConverter<DecisionAction>))]
public enum DecisionAction
{
    [JsonStringEnumMemberName("suggest")]
    Suggest
}

[McpServerToolType]
public static class ExcelDecisionTool
{
    /// <summary>
    /// Suggest a worksheet and worksheet action for the supplied goal. With execute=true and
    /// ordered steps, selected supported actions are applied to the workbook session.
    /// Optional plan steps are all resolved against worksheet names from before the plan runs,
    /// while execution tracks successful renames for later operations. Decisions are disabled
    /// unless EXCELMCP_DECISIONS=on. Cloud inference also requires allow_cloud=true.
    /// </summary>
    /// <param name="action">Suggest a worksheet and action.</param>
    /// <param name="workbook_session_id">Current workbook session to inspect.</param>
    /// <param name="goal">Desired worksheet outcome.</param>
    /// <param name="allow_cloud">Allow cloud inference when enabled by local configuration.</param>
    /// <param name="threshold">Minimum confidence from 0.5 to 1; default 0.75.</param>
    /// <param name="steps">Optional ordered plan of 1-10 strings or objects with text and action args.</param>
    /// <param name="execute">Execute selected steps in order; requires steps.</param>
    [McpServerTool(Name = "excel_choose", Title = "Choose Worksheet", Destructive = true, Idempotent = false)]
    [Description("Suggest a worksheet and sheet operation from a goal. By default it is advisory. With execute=true, every step must be selected and every selected step's args are validated before any action runs; if a step abstains, nothing executes. Otherwise steps run in order and stop at the first failure. Steps may be strings or {text,args} objects; only text is sent to the decision model. Successful renames update later operations. Deleting a worksheet removes its contents and may break references. Requires EXCELMCP_DECISIONS=on. Only permit cloud processing with permission to send the goal, worksheet names and step text.")]
    [McpMeta("category", "decision")]
    [McpMeta("requiresSession", true)]
    public static Task<CallToolResult> ExcelChoose(
        [Description("Use suggest to request a worksheet and operation in a single decision.")] DecisionAction action,
        ServiceBridge.ServiceBridge bridge,
        [Description("The active workbook session to inspect."), McpActionParameter("suggest", Required = true)] string workbook_session_id,
        [Description("Describe the intended worksheet change."), McpActionParameter("suggest", Required = true)] string goal,
        [Description("Permit sending the goal, worksheet names, actions and optional steps to a non-local endpoint."), McpActionParameter("suggest"), DefaultValue(false)] bool allow_cloud = false,
        [Description("Minimum probability for both selections from 0.5 to 1."), McpActionParameter("suggest"), DefaultValue(0.75)] double threshold = 0.75,
        [Description("Optional ordered plan of 1-10 strings or {text,args} objects. Args are action parameters, such as newName for rename or beforeSheet for move; only text is sent to the model."), McpActionParameter("suggest")] JsonElement[]? steps = null,
        [Description("Apply selected steps in order; requires steps. A failed operation stops later execution without undoing completed steps."), McpActionParameter("suggest"), DefaultValue(false)] bool execute = false,
        CancellationToken cancellationToken = default) =>
        ExcelToolsBase.ExecuteToolActionAsync("excel_choose", "suggest", async () =>
        {
            if (action != DecisionAction.Suggest)
                throw new ArgumentOutOfRangeException(nameof(action));
            if (string.IsNullOrWhiteSpace(workbook_session_id))
                throw new ArgumentException("workbook_session_id is required.");
            if (string.IsNullOrWhiteSpace(goal))
                throw new ArgumentException("goal is required.");
            if (!double.IsFinite(threshold) || threshold is < 0.5 or > 1)
                throw new ArgumentException("threshold must be a finite number between 0.5 and 1.");
            IReadOnlyList<WorksheetDecisionPlanStep>? parsedSteps = null;
            if (steps is not null)
            {
                try
                {
                    parsedSteps = WorksheetDecisionPlan.Parse(steps);
                }
                catch (ArgumentException ex)
                {
                    return ResultJson.Read(JsonSerializer.Serialize(new
                    {
                        success = false,
                        errorMessage = ex.Message,
                        errorCategory = "InvalidInput"
                    }, ExcelToolsBase.JsonOptions), "excel_choose.suggest");
                }
            }
            if (execute && parsedSteps is null)
                return ResultJson.Read("""{"success":false,"errorMessage":"execute requires steps.","errorCategory":"InvalidInput"}""",
                    "excel_choose.suggest");

            try
            {
                LocalDecision.EnsureEnabled(allow_cloud);
            }
            catch (InvalidOperationException ex)
            {
                return ResultJson.Read(null, "excel_choose.suggest", delivered: false,
                    message: ex.Message, category: "InvalidInput", sessionId: workbook_session_id);
            }
            catch (ArgumentException ex)
            {
                return ResultJson.Read(null, "excel_choose.suggest", delivered: false,
                    message: ex.Message, category: "InvalidInput", sessionId: workbook_session_id);
            }

            var response = await bridge.SendAsync(
                "sheet.list", workbook_session_id, cancellationToken: cancellationToken);
            var sheetOutcome = ExcelToolsBase.ReadServiceResponse(response, "sheet.list");
            if (!sheetOutcome.Success)
                return sheetOutcome;
            if (string.IsNullOrWhiteSpace(response.Result))
                throw new InvalidOperationException("Service returned an invalid worksheet list response.");

            var sheetList = ServiceProtocol.Deserialize<WorksheetListResult>(response.Result)
                ?? throw new InvalidOperationException("Service returned an invalid worksheet list response.");
            var targets = WorksheetDecisionCandidates.CreateTargets(
                sheetList.Worksheets.Select(sheet => sheet.Name));
            string result;
            if (steps is null)
            {
                var decision = await LocalDecision.ChooseAsync(
                    goal,
                    "sheet",
                    targets,
                    WorksheetDecisionCandidates.Actions,
                    allow_cloud,
                    threshold,
                    cancellationToken: cancellationToken);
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
                    outputTokens = decision.OutputTokens
                }, ExcelToolsBase.JsonOptions);
            }
            else
            {
                var plan = await LocalDecision.ChoosePlanAsync(
                    goal,
                    "sheet",
                    targets,
                    WorksheetDecisionCandidates.Actions,
                    parsedSteps!.Select(step => step.Text).ToArray(),
                    allow_cloud,
                    threshold,
                    cancellationToken: cancellationToken);
                var executions = execute
                    ? await ExecutePlanAsync(plan.Steps, parsedSteps!, workbook_session_id, bridge, cancellationToken)
                    : plan.Steps.Select(_ => StepExecution.NotRun).ToArray();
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
                    ["outputTokens"] = plan.OutputTokens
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
                result = payload.ToJsonString(ExcelToolsBase.JsonOptions);
            }

            return ResultJson.Read(result, "excel_choose.suggest");
        }, cancellationToken);

    private static async Task<StepExecution[]> ExecutePlanAsync(
        IReadOnlyList<LocalDecisions.PlanStep> plan,
        IReadOnlyList<WorksheetDecisionPlanStep> inputs,
        string sessionId,
        ServiceBridge.ServiceBridge bridge,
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
                using var args = JsonDocument.Parse(request.Args!);
                var response = await bridge.SendAsync(
                    request.Command,
                    request.SessionId,
                    args.RootElement,
                    cancellationToken: cancellationToken);
                var outcome = ExcelToolsBase.ReadServiceResponse(response, request.Command);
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
            }, ExcelToolsBase.JsonOptions)!.AsObject();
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
}
