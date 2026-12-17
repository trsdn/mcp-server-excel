using System.ComponentModel;
using LocalDecisions;
using Sbroenne.ExcelMcp.CLI.Infrastructure;
using Sbroenne.ExcelMcp.CLI.Telemetry;
using Sbroenne.ExcelMcp.Service;
using Spectre.Console.Cli;

namespace Sbroenne.ExcelMcp.CLI.Commands;

internal sealed class VerifyCommand : AsyncCommand<VerifyCommand.Settings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.SessionId))
            return CliErrorOutput.WriteError("Session ID is required. Use --session <id>.");
        if (string.IsNullOrWhiteSpace(settings.Expectation))
            return CliErrorOutput.WriteError("An expectation is required. Use --expect <text>.");
        if (settings.Expectation.Length > 500)
            return CliErrorOutput.WriteError("--expect must be at most 500 characters.");
        if (!double.IsFinite(settings.Threshold) || settings.Threshold is < 0.5 or > 1)
            return CliErrorOutput.WriteError("--threshold must be a finite number between 0.5 and 1.");

        using var overrides = LocalDecision.Override(settings.Model, settings.Account, settings.Escalate);
        if (DecisionCommandSupport.EnsureEnabled(settings.AllowCloud) is { } disabled)
            return disabled;

        using var client = await CliCommandRuntime.Current.ClientFactory.ConnectAsync(cancellationToken);
        var verify = new WorksheetDecisionRun(settings.SessionId, (request, ct) =>
            CliTelemetry.TrackCommandAsync(request, () => client.SendAsync(request, ct)));
        return await DecisionCommandSupport.ReportFailuresAsync(async () =>
        {
            var (result, collectMs, totalMs) = await verify.VerifyAsync(
                settings.Expectation, settings.AllowCloud, settings.Threshold, cancellationToken);
            return CliResultOutput.WriteJson(WorksheetDecisionRun.SerializeVerify(result, collectMs, totalMs), "verify");
        }, verify, "verify", cancellationToken);
    }

    internal sealed class Settings : CommandSettings
    {
        [CommandOption("-s|--session <SESSION>")]
        [Description("Workbook session ID to inspect")]
        public string SessionId { get; init; } = string.Empty;

        [CommandOption("--expect <TEXT>")]
        [Description("Expectation to check against the current worksheet names (1-500 characters)")]
        public string Expectation { get; init; } = string.Empty;

        [CommandOption("--allow-cloud")]
        [Description("Allow cloud inference, sending the expectation and worksheet names")]
        public bool AllowCloud { get; init; }

        [CommandOption("--threshold <THRESHOLD>")]
        [Description("Probability from 0.5 to 1 needed for verified, or its complement for not-verified (default: 0.75)")]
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
