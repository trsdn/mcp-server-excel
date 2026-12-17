using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using Sbroenne.ExcelMcp.CLI.Infrastructure;
using Sbroenne.ExcelMcp.CLI.Telemetry;
using Sbroenne.ExcelMcp.Service;
using Spectre.Console.Cli;

namespace Sbroenne.ExcelMcp.CLI.Commands;

internal sealed class RunCommand : AsyncCommand<RunCommand.Settings>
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
        if (settings.Allowed is not null && (settings.Steps is { Length: > 0 } || settings.StepsJson is not null))
            return CliErrorOutput.WriteError("--allowed cannot be combined with --step or --steps-json.");

        IReadOnlyList<RunStepInput>? steps = null;
        try
        {
            IReadOnlyList<WorksheetDecisionPlanStep>? jsonSteps = null;
            if (settings.StepsJson is not null)
            {
                var json = settings.StepsJson == "-"
                    ? await CliCommandRuntime.Current.Input.ReadToEndAsync(cancellationToken)
                    : await File.ReadAllTextAsync(Path.GetFullPath(settings.StepsJson), cancellationToken);
                jsonSteps = WorksheetDecisionPlan.ParseJson(json, LocalDecision.MaxRunSteps);
            }
            if (settings.Allowed is null)
                steps = WorksheetDecisionRun.CreateRunSteps(settings.Steps, jsonSteps);
        }
        catch (ArgumentException ex)
        {
            return CliErrorOutput.WriteError(ex.Message);
        }
        catch (IOException ex)
        {
            return CliErrorOutput.WriteException(ex, "InvalidInput");
        }
        catch (UnauthorizedAccessException ex)
        {
            return CliErrorOutput.WriteException(ex, "InvalidInput");
        }

        using var overrides = LocalDecision.Override(settings.Model, settings.Account, settings.Escalate);
        if (settings.Allowed is null && DecisionCommandSupport.EnsureEnabled(settings.AllowCloud) is { } disabled)
            return disabled;

        ICliRequestClient? client = null;
        try
        {
            var run = new WorksheetDecisionRun(settings.SessionId, async (request, ct) =>
            {
                client ??= await CliCommandRuntime.Current.ClientFactory.ConnectAsync(ct);
                return await CliTelemetry.TrackCommandAsync(request, () => client.SendAsync(request, ct));
            });
            return await DecisionCommandSupport.ReportFailuresAsync(async () =>
            {
                var result = settings.Allowed is { } allowed
                    ? await run.RunAllowedAsync(settings.Goal, allowed, settings.AllowCloud, settings.Threshold, cancellationToken)
                    : await run.RunAsync(settings.Goal, steps!, settings.AllowCloud, settings.Threshold, cancellationToken);
                return CliResultOutput.WriteJson(run.SerializeRun(result), "run");
            }, run, "run", cancellationToken);
        }
        finally
        {
            client?.Dispose();
        }
    }

    internal sealed class Settings : CommandSettings
    {
        [CommandOption("-s|--session <SESSION>")]
        [Description("Workbook session ID to change")]
        public string SessionId { get; init; } = string.Empty;

        [CommandOption("--goal <GOAL>")]
        [Description("Overall workbook outcome; sent to the model with each step")]
        public string Goal { get; init; } = string.Empty;

        [CommandOption("--step <TEXT>")]
        [Description("One run step (repeatable, 1-200 characters); resolved against the current worksheets and executed before the next step")]
        public string[]? Steps { get; init; }

        [CommandOption("--steps-json <FILE>")]
        [Description("JSON file, or - for stdin, with steps like choose --steps: strings or {text,args} objects; appended after --step; 1-20 steps in total")]
        public string? StepsJson { get; init; }

        [CommandOption("--allowed <JSON>")]
        [Description("Instead of --step or --steps-json, let the model choose and execute from a JSON array of " + AllowedWorkbookAction.Help)]
        public string? Allowed { get; init; }

        [CommandOption("--allow-cloud")]
        [Description("Allow cloud inference using the goal and actions plus worksheet names and steps, or approved labels and completion history")]
        public bool AllowCloud { get; init; }

        [CommandOption("--threshold <THRESHOLD>")]
        [Description("Minimum decision confidence from 0.5 to 1 (default: 0.75)")]
        public double Threshold { get; init; } = 0.75;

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

internal static class DecisionCommandSupport
{
    /// <summary>Checks the switch and consent and starts the token prefetch; returns an exit code on failure.</summary>
    internal static int? EnsureEnabled(bool allowCloud)
    {
        try
        {
            LocalDecision.EnsureEnabled(allowCloud, prefetch: true);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return CliErrorOutput.WriteError(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return CliErrorOutput.WriteError(ex.Message);
        }
    }

    /// <summary>
    /// Runs a run or verify command and reports worksheet list, decision endpoint, transport and input failures
    /// as a failed result instead of an unhandled exception.
    /// </summary>
    internal static async Task<int> ReportFailuresAsync(
        Func<Task<int>> operation, WorksheetDecisionRun decision, string command, CancellationToken cancellationToken)
    {
        try
        {
            return await operation();
        }
        catch (InvalidOperationException) when (decision.ListFailure is { } failure)
        {
            return CliResultOutput.Write(failure, command);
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
        catch (IOException ex)
        {
            return CliErrorOutput.WriteException(ex, "Connectivity");
        }
        catch (JsonException ex)
        {
            return CliErrorOutput.WriteException(ex, "InvalidResponse");
        }
        catch (ArgumentException ex)
        {
            return CliErrorOutput.WriteError(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return CliErrorOutput.WriteError(ex.Message);
        }
    }
}
