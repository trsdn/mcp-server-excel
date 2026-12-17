using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalDecisions;
using Sbroenne.ExcelMcp.CLI.Infrastructure;
using Sbroenne.ExcelMcp.Service;
using Spectre.Console.Cli;

namespace Sbroenne.ExcelMcp.CLI.Commands;

internal sealed class DecisionStatusCommand : Command
{
    public override int Execute(CommandContext context, CancellationToken cancellationToken) =>
        DecisionCommandOutput.Write(LocalDecision.Status, "decision.status");
}

internal sealed class DecisionEnableCommand : Command
{
    public override int Execute(CommandContext context, CancellationToken cancellationToken) =>
        DecisionCommandOutput.Write(() => LocalDecision.SetEnabled(true), "decision.enable");
}

internal sealed class DecisionDisableCommand : Command
{
    public override int Execute(CommandContext context, CancellationToken cancellationToken) =>
        DecisionCommandOutput.Write(() => LocalDecision.SetEnabled(false), "decision.disable");
}

internal sealed class DecisionResetCommand : Command
{
    public override int Execute(CommandContext context, CancellationToken cancellationToken) =>
        DecisionCommandOutput.Write(LocalDecision.Reset, "decision.reset");
}

internal sealed class DecisionSetCommand : Command<DecisionSetCommand.Settings>
{
    internal const string Usage =
        "Usage: excelcli decision set [--preset ms11|luna] [--endpoint <URL>] [--format systemone|decisions] " +
        "[--model <MODEL>] [--auth gh|none|env:VARIABLE] [--account <LOGIN>] [--escalate auto|luna|ms11|none|<MODEL>]";

    public override int Execute(
        CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (settings.Preset is null && settings.Endpoint is null && settings.Format is null && settings.Model is null &&
            settings.Auth is null && settings.Account is null && settings.Escalate is null)
        {
            CliCommandRuntime.Current.Error.WriteLine(Usage);
            return CliErrorOutput.WriteError(
                "Nothing to set. Pass --preset ms11|luna, --endpoint, --format, --model, --auth, --account or --escalate.");
        }

        return DecisionCommandOutput.Write(
            () => LocalDecision.Configure(
                endpoint: settings.Endpoint,
                format: settings.Format,
                model: settings.Model,
                auth: settings.Auth,
                escalate: settings.Escalate,
                account: settings.Account,
                preset: settings.Preset),
            "decision.set");
    }

    internal sealed class Settings : CommandSettings
    {
        [CommandOption("--preset <PRESET>")]
        [Description("ms11 (System One, microsoft-decision-1-1) or luna (gpt-6-luna-decisions); sets endpoint, format, model and gh auth, which other options then override")]
        public string? Preset { get; init; }

        [CommandOption("--endpoint <URL>")]
        [Description("HTTPS endpoint or loopback HTTP endpoint")]
        public string? Endpoint { get; init; }

        [CommandOption("--format <FORMAT>")]
        [Description("Endpoint format: systemone or decisions")]
        public string? Format { get; init; }

        [CommandOption("--model <MODEL>")]
        [Description("Decision model ID")]
        public string? Model { get; init; }

        [CommandOption("--auth <AUTH>")]
        [Description("Authentication: gh, none, or env:VARIABLE")]
        public string? Auth { get; init; }

        [CommandOption("--account <LOGIN>")]
        [Description("GitHub login whose gh token is used (gh authentication only); empty clears it")]
        public string? Account { get; init; }

        [CommandOption("--escalate <MODEL>")]
        [Description("Escalation: auto, luna, ms11, none, or a model ID")]
        public string? Escalate { get; init; }
    }
}

internal static class DecisionCommandOutput
{
    internal static int Write(Func<object> getResult, string command)
    {
        try
        {
            var json = JsonSerializer.SerializeToNode(getResult(), ServiceProtocol.JsonOptions);
            if (json is not JsonObject result)
                return CliErrorOutput.WriteError("Decision settings returned an invalid response.", "InvalidResponse");

            result["success"] = true;
            return CliResultOutput.WriteJson(result.ToJsonString(ServiceProtocol.JsonOptions), command);
        }
        catch (ArgumentException ex)
        {
            return CliErrorOutput.WriteException(ex, "InvalidInput");
        }
        catch (InvalidOperationException ex)
        {
            return CliErrorOutput.WriteException(ex, "InvalidInput");
        }
        catch (IOException ex)
        {
            return CliErrorOutput.WriteException(ex, "IoError");
        }
        catch (UnauthorizedAccessException ex)
        {
            return CliErrorOutput.WriteException(ex, "AccessDenied");
        }
    }
}
