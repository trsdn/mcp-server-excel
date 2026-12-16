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
    public override int Execute(
        CommandContext context, Settings settings, CancellationToken cancellationToken) =>
        DecisionCommandOutput.Write(
            () => LocalDecision.Configure(
                settings.Endpoint,
                settings.Format,
                settings.Model,
                settings.Auth,
                settings.Escalate),
            "decision.set");

    internal sealed class Settings : CommandSettings
    {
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

        [CommandOption("--escalate <MODEL>")]
        [Description("Escalation model, auto, or none")]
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
