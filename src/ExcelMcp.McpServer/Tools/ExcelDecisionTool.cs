using System.ComponentModel;
using System.Diagnostics;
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
    Suggest,

    [JsonStringEnumMemberName("run")]
    Run,

    [JsonStringEnumMemberName("verify")]
    Verify
}

[McpServerToolType]
public static class ExcelDecisionTool
{
    /// <summary>
    /// Suggest a worksheet and worksheet action for the supplied goal, run worksheet steps one at a time, or verify
    /// an expectation against the current worksheet names. With suggest, execute=true and ordered steps, selected
    /// supported actions are applied to the workbook session. Decisions are disabled unless EXCELMCP_DECISIONS=on.
    /// Cloud inference also requires allow_cloud=true.
    /// </summary>
    /// <param name="action">suggest, run, or verify.</param>
    /// <param name="workbook_session_id">Current workbook session to inspect.</param>
    /// <param name="goal">Desired worksheet outcome (suggest and run).</param>
    /// <param name="allow_cloud">Allow cloud inference when enabled by local configuration.</param>
    /// <param name="threshold">Minimum confidence from 0.5 to 1; default 0.75.</param>
    /// <param name="steps">Ordered steps: 1-10 for suggest, 1-20 for run; strings or objects with text and action args.</param>
    /// <param name="execute">Execute selected suggest steps in order; requires steps.</param>
    /// <param name="expectation">Expectation to check against the worksheet names (verify).</param>
    /// <param name="model">Decision model for this call only: a preset (ms11, luna) or a model ID.</param>
    /// <param name="account">GitHub login whose gh token authenticates this call.</param>
    /// <param name="escalate">Escalation for this call only: auto, luna, ms11, none, or a model ID.</param>
    [McpServerTool(Name = "excel_choose", Title = "Choose Worksheet", Destructive = true, Idempotent = false)]
    [Description("Decide worksheet operations from a goal. suggest: returns a worksheet and sheet operation; it is advisory unless execute=true, which requires every step to be selected and validates every step's args before any action runs; steps then run in order and stop at the first failure. run: resolves each step against the current worksheets, executes it, then resolves the next step (outcome completed, abstained, stuck, stale or failed; completed steps are not undone). verify: checks an expectation against the current worksheet names (outcome verified, not-verified or uncertain). Steps may be strings or {text,args} objects; only text is sent to the decision model. Deleting a worksheet removes its contents and may break references. Requires EXCELMCP_DECISIONS=on. Only permit cloud processing with permission to send the goal or expectation, worksheet names and step text.")]
    [McpMeta("category", "decision")]
    [McpMeta("requiresSession", true)]
    public static Task<CallToolResult> ExcelChoose(
        [Description("suggest: request a worksheet and operation (optionally a plan to execute). run: execute steps one at a time against the current worksheets. verify: check an expectation against the current worksheet names.")] DecisionAction action,
        ServiceBridge.ServiceBridge bridge,
        [Description("The active workbook session to inspect."), McpActionParameter("suggest", Required = true), McpActionParameter("run", Required = true), McpActionParameter("verify", Required = true)] string workbook_session_id,
        [Description("Describe the intended worksheet change. Required for suggest and run."), McpActionParameter("suggest", Required = true), McpActionParameter("run", Required = true)] string? goal = null,
        [Description("Permit sending the goal or expectation, worksheet names, actions and optional steps to a non-local endpoint."), McpActionParameter("suggest"), McpActionParameter("run"), McpActionParameter("verify"), DefaultValue(false)] bool allow_cloud = false,
        [Description("Minimum probability from 0.5 to 1 for selections, or for verified (its complement for not-verified)."), McpActionParameter("suggest"), McpActionParameter("run"), McpActionParameter("verify"), DefaultValue(0.75)] double threshold = 0.75,
        [Description("Ordered steps: 1-10 for suggest, 1-20 for run (required); strings or {text,args} objects. Args are action parameters, such as newName for rename or beforeSheet for move; only text is sent to the model."), McpActionParameter("suggest"), McpActionParameter("run", Required = true)] JsonElement[]? steps = null,
        [Description("suggest only: apply selected steps in order; requires steps. A failed operation stops later execution without undoing completed steps."), McpActionParameter("suggest"), DefaultValue(false)] bool execute = false,
        [Description("verify only: expectation to check against the current worksheet names, at most 500 characters."), McpActionParameter("verify", Required = true)] string? expectation = null,
        [Description("Decision model for this call only: a preset (ms11, luna) or a model ID."), McpActionParameter("suggest"), McpActionParameter("run"), McpActionParameter("verify")] string? model = null,
        [Description("GitHub login whose gh token authenticates this call (gh authentication only)."), McpActionParameter("suggest"), McpActionParameter("run"), McpActionParameter("verify")] string? account = null,
        [Description("Escalation for this call only: auto, luna, ms11, none, or a model ID."), McpActionParameter("suggest"), McpActionParameter("run"), McpActionParameter("verify")] string? escalate = null,
        CancellationToken cancellationToken = default)
    {
        var actionName = action switch
        {
            DecisionAction.Run => "run",
            DecisionAction.Verify => "verify",
            _ => "suggest"
        };
        return ExcelToolsBase.ExecuteToolActionAsync("excel_choose", actionName, async () =>
        {
            if (!Enum.IsDefined(action))
                throw new ArgumentOutOfRangeException(nameof(action));
            if (string.IsNullOrWhiteSpace(workbook_session_id))
                throw new ArgumentException("workbook_session_id is required.");
            if (action != DecisionAction.Verify && string.IsNullOrWhiteSpace(goal))
                throw new ArgumentException("goal is required.");
            if (action == DecisionAction.Verify && string.IsNullOrWhiteSpace(expectation))
                throw new ArgumentException("expectation is required.");
            if (expectation is { Length: > 500 })
                throw new ArgumentException("expectation must be at most 500 characters.");
            if (!double.IsFinite(threshold) || threshold is < 0.5 or > 1)
                throw new ArgumentException("threshold must be a finite number between 0.5 and 1.");

            using var overrides = LocalDecision.Override(model, account, escalate);
            return action switch
            {
                DecisionAction.Run => await RunAsync(
                    bridge, workbook_session_id, goal!, steps, allow_cloud, threshold, cancellationToken),
                DecisionAction.Verify => await VerifyAsync(
                    bridge, workbook_session_id, expectation!, allow_cloud, threshold, cancellationToken),
                _ => await SuggestAsync(
                    bridge, workbook_session_id, goal!, steps, execute, allow_cloud, threshold, cancellationToken)
            };
        }, cancellationToken);
    }

    private static async Task<ResultJson> SuggestAsync(
        ServiceBridge.ServiceBridge bridge,
        string workbook_session_id,
        string goal,
        JsonElement[]? steps,
        bool execute,
        bool allow_cloud,
        double threshold,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<WorksheetDecisionPlanStep>? parsedSteps = null;
        if (steps is not null)
        {
            try
            {
                parsedSteps = WorksheetDecisionPlan.Parse(steps);
            }
            catch (ArgumentException ex)
            {
                return InvalidInput(ex.Message, "excel_choose.suggest");
            }
        }
        if (execute && parsedSteps is null)
            return InvalidInput("execute requires steps.", "excel_choose.suggest");

        var total = Stopwatch.StartNew();
        if (EnsureEnabled(allow_cloud, "excel_choose.suggest", workbook_session_id) is { } disabled)
            return disabled;

        var response = await bridge.SendAsync(
            "sheet.list", workbook_session_id, cancellationToken: cancellationToken);
        var sheetOutcome = ExcelToolsBase.ReadServiceResponse(response, "sheet.list");
        if (!sheetOutcome.Success)
            return sheetOutcome;
        if (string.IsNullOrWhiteSpace(response.Result))
            throw new InvalidOperationException(WorksheetDecisionRun.InvalidListMessage);

        var sheetList = ServiceProtocol.Deserialize<WorksheetListResult>(response.Result)
            ?? throw new InvalidOperationException(WorksheetDecisionRun.InvalidListMessage);
        var targets = WorksheetDecisionCandidates.CreateTargets(
            sheetList.Worksheets.Select(sheet => sheet.Name));
        var collectMs = total.ElapsedMilliseconds;
        string result;
        if (parsedSteps is null)
        {
            var decision = await LocalDecision.ChooseAsync(
                goal,
                "sheet",
                targets,
                WorksheetDecisionCandidates.Actions,
                allow_cloud,
                threshold,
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
            }, ExcelToolsBase.JsonOptions);
        }
        else
        {
            var plan = await LocalDecision.ChoosePlanAsync(
                goal,
                "sheet",
                targets,
                WorksheetDecisionCandidates.Actions,
                parsedSteps.Select(step => step.Text).ToArray(),
                allow_cloud,
                threshold,
                WorksheetDecisionCandidates.DecisionActionDescriptions,
                cancellationToken);
            var decideMs = total.ElapsedMilliseconds - collectMs;
            var executions = execute
                ? await ExecutePlanAsync(plan.Steps, parsedSteps, workbook_session_id, bridge, cancellationToken)
                : plan.Steps.Select(_ => StepExecution.NotRun).ToArray();
            var timings = new JsonObject { ["collect"] = collectMs, ["decide"] = decideMs };
            if (execute)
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
            result = payload.ToJsonString(ExcelToolsBase.JsonOptions);
        }

        return ResultJson.Read(result, "excel_choose.suggest");
    }

    private static async Task<ResultJson> RunAsync(
        ServiceBridge.ServiceBridge bridge,
        string workbook_session_id,
        string goal,
        JsonElement[]? steps,
        bool allow_cloud,
        double threshold,
        CancellationToken cancellationToken)
    {
        const string Command = "excel_choose.run";
        if (steps is null)
            return InvalidInput("run requires steps.", Command);

        IReadOnlyList<RunStepInput> runSteps;
        try
        {
            runSteps = WorksheetDecisionRun.CreateRunSteps(
                null, WorksheetDecisionPlan.Parse(steps, LocalDecision.MaxRunSteps));
        }
        catch (ArgumentException ex)
        {
            return InvalidInput(ex.Message, Command);
        }

        if (EnsureEnabled(allow_cloud, Command, workbook_session_id) is { } disabled)
            return disabled;

        var run = new WorksheetDecisionRun(workbook_session_id, (request, ct) => SendAsync(bridge, request, ct));
        RunResult result;
        try
        {
            result = await run.RunAsync(goal, runSteps, allow_cloud, threshold, cancellationToken);
        }
        catch (InvalidOperationException) when (run.ListFailure is { } failure)
        {
            return failure;
        }

        return ResultJson.Read(WorksheetDecisionRun.SerializeRun(result, run.StepFailureCategory), Command);
    }

    private static async Task<ResultJson> VerifyAsync(
        ServiceBridge.ServiceBridge bridge,
        string workbook_session_id,
        string expectation,
        bool allow_cloud,
        double threshold,
        CancellationToken cancellationToken)
    {
        const string Command = "excel_choose.verify";
        if (EnsureEnabled(allow_cloud, Command, workbook_session_id) is { } disabled)
            return disabled;

        var verify = new WorksheetDecisionRun(workbook_session_id, (request, ct) => SendAsync(bridge, request, ct));
        try
        {
            var (result, collectMs, totalMs) = await verify.VerifyAsync(
                expectation, allow_cloud, threshold, cancellationToken);
            return ResultJson.Read(WorksheetDecisionRun.SerializeVerify(result, collectMs, totalMs), Command);
        }
        catch (InvalidOperationException) when (verify.ListFailure is { } failure)
        {
            return failure;
        }
    }

    private static ResultJson? EnsureEnabled(bool allowCloud, string command, string sessionId)
    {
        try
        {
            LocalDecision.EnsureEnabled(allowCloud, prefetch: true);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ResultJson.Read(null, command, delivered: false,
                message: ex.Message, category: "InvalidInput", sessionId: sessionId);
        }
        catch (ArgumentException ex)
        {
            return ResultJson.Read(null, command, delivered: false,
                message: ex.Message, category: "InvalidInput", sessionId: sessionId);
        }
    }

    private static ResultJson InvalidInput(string message, string command) =>
        ResultJson.Read(JsonSerializer.Serialize(new
        {
            success = false,
            errorMessage = message,
            errorCategory = "InvalidInput"
        }, ExcelToolsBase.JsonOptions), command);

    private static async Task<ServiceResponse> SendAsync(
        ServiceBridge.ServiceBridge bridge, ServiceRequest request, CancellationToken cancellationToken)
    {
        using var args = request.Args is null ? null : JsonDocument.Parse(request.Args);
        return await bridge.SendAsync(
            request.Command, request.SessionId, args?.RootElement, cancellationToken: cancellationToken);
    }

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
