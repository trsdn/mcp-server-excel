using System.Text.Json;

namespace Sbroenne.ExcelMcp.Service;

internal sealed record WorksheetDecisionPlanStep(
    string Text,
    IReadOnlyDictionary<string, string> Args);

internal static class WorksheetDecisionPlan
{
    private static readonly HashSet<string> SupportedArgumentNames =
        new(["newName", "targetName", "beforeSheet", "afterSheet"], StringComparer.Ordinal);

    internal static string StepsError(int maxSteps) =>
        $"steps must be a JSON array containing 1-{maxSteps} non-empty strings or objects with text and optional args; each text must be 1-200 characters.";

    internal static IReadOnlyList<WorksheetDecisionPlanStep> ParseJson(
        string json, int maxSteps = LocalDecisions.LocalDecision.MaxPlanSteps)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new ArgumentException(StepsError(maxSteps));
        }

        using (document)
            return Parse(document.RootElement, maxSteps);
    }

    internal static IReadOnlyList<WorksheetDecisionPlanStep> Parse(
        JsonElement[] steps, int maxSteps = LocalDecisions.LocalDecision.MaxPlanSteps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return Parse(JsonSerializer.SerializeToElement(steps), maxSteps);
    }

    private static List<WorksheetDecisionPlanStep> Parse(JsonElement root, int maxSteps)
    {
        var stepsError = StepsError(maxSteps);
        if (root.ValueKind != JsonValueKind.Array ||
            root.GetArrayLength() < 1 || root.GetArrayLength() > maxSteps)
            throw new ArgumentException(stepsError);

        var parsed = new List<WorksheetDecisionPlanStep>();
        foreach (var element in root.EnumerateArray())
        {
            string? text;
            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            if (element.ValueKind == JsonValueKind.String)
            {
                text = element.GetString();
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                text = null;
                var hasText = false;
                var hasArgs = false;
                foreach (var property in element.EnumerateObject())
                {
                    switch (property.Name)
                    {
                        case "text" when property.Value.ValueKind == JsonValueKind.String:
                            if (hasText)
                                throw new ArgumentException(stepsError);
                            hasText = true;
                            text = property.Value.GetString();
                            break;
                        case "args" when property.Value.ValueKind == JsonValueKind.Object:
                            if (hasArgs)
                                throw new ArgumentException(stepsError);
                            hasArgs = true;
                            foreach (var argument in property.Value.EnumerateObject())
                            {
                                if (!SupportedArgumentNames.Contains(argument.Name) ||
                                    argument.Value.ValueKind != JsonValueKind.String ||
                                    !args.TryAdd(argument.Name, argument.Value.GetString()!))
                                    throw new ArgumentException(
                                        "Step args may contain only string values for newName, targetName, beforeSheet, or afterSheet.");
                            }
                            break;
                        default:
                            throw new ArgumentException(stepsError);
                    }
                }
            }
            else
            {
                throw new ArgumentException(stepsError);
            }

            if (string.IsNullOrWhiteSpace(text) || text.Length > 200)
                throw new ArgumentException(stepsError);
            if (args.Values.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException("Step args values must be non-empty strings.");
            if (args.ContainsKey("beforeSheet") && args.ContainsKey("afterSheet"))
                throw new ArgumentException("Move args cannot include both beforeSheet and afterSheet.");

            parsed.Add(new WorksheetDecisionPlanStep(text, args));
        }

        return parsed;
    }

    internal static ServiceRequest CreateRequest(
        LocalDecisions.PlanStep decision,
        WorksheetDecisionPlanStep input,
        string sessionId,
        IDictionary<string, string> renamedSheets)
    {
        ValidateArguments(decision, input);

        var target = ResolveCurrentName(decision.Target!, renamedSheets);
        object args = decision.Action switch
        {
            "sheet.rename" => new
            {
                oldName = target,
                newName = RequiredArgument(input, "newName", decision.Step)
            },
            "sheet.copy" => new
            {
                sourceName = target,
                targetName = RequiredArgument(input, "targetName", decision.Step)
            },
            "sheet.delete" => DeleteArguments(input, decision.Step, target),
            "sheet.move" => MoveArguments(input, decision.Step, target, renamedSheets),
            _ => throw new ArgumentException(
                $"Step {decision.Step} selected unsupported worksheet action '{decision.Action}'.")
        };

        return new ServiceRequest
        {
            Command = decision.Action,
            SessionId = sessionId,
            Args = System.Text.Json.JsonSerializer.Serialize(args, ServiceProtocol.JsonOptions)
        };
    }

    internal static void ValidateArguments(
        LocalDecisions.PlanStep decision,
        WorksheetDecisionPlanStep input)
    {
        if (decision.Outcome != "selected" ||
            string.IsNullOrWhiteSpace(decision.Target) ||
            string.IsNullOrWhiteSpace(decision.Action))
            throw new ArgumentException("Only selected worksheet steps can be executed.");

        switch (decision.Action)
        {
            case "sheet.rename":
                _ = RequiredArgument(input, "newName", decision.Step);
                break;
            case "sheet.copy":
                _ = RequiredArgument(input, "targetName", decision.Step);
                break;
            case "sheet.delete":
                EnsureAllowedArguments(input, decision.Step);
                break;
            case "sheet.move":
                EnsureAllowedArguments(input, decision.Step, "beforeSheet", "afterSheet");
                break;
            default:
                throw new ArgumentException(
                    $"Step {decision.Step} selected unsupported worksheet action '{decision.Action}'.");
        }
    }

    internal static void RecordSuccessfulRename(
        LocalDecisions.PlanStep decision,
        WorksheetDecisionPlanStep input,
        IDictionary<string, string> renamedSheets)
    {
        if (decision.Action != "sheet.rename" || decision.Target is null ||
            !input.Args.TryGetValue("newName", out var newName))
            return;

        var currentName = ResolveCurrentName(decision.Target, renamedSheets);
        renamedSheets[decision.Target] = newName;
        renamedSheets[currentName] = newName;
    }

    private static object MoveArguments(
        WorksheetDecisionPlanStep input,
        int step,
        string target,
        IDictionary<string, string> renamedSheets)
    {
        EnsureAllowedArguments(input, step, "beforeSheet", "afterSheet");
        var beforeSheet = input.Args.TryGetValue("beforeSheet", out var before)
            ? ResolveCurrentName(before, renamedSheets)
            : null;
        var afterSheet = input.Args.TryGetValue("afterSheet", out var after)
            ? ResolveCurrentName(after, renamedSheets)
            : null;
        return new { sheetName = target, beforeSheet, afterSheet };
    }

    private static object DeleteArguments(
        WorksheetDecisionPlanStep input,
        int step,
        string target)
    {
        EnsureAllowedArguments(input, step);
        return new { sheetName = target };
    }

    private static string RequiredArgument(WorksheetDecisionPlanStep input, string name, int step)
    {
        EnsureAllowedArguments(input, step, name);
        if (!input.Args.TryGetValue(name, out var value))
            throw new ArgumentException($"Step {step} requires the '{name}' value in args.");
        return value;
    }

    private static void EnsureAllowedArguments(
        WorksheetDecisionPlanStep input,
        int step,
        params string[] allowed)
    {
        var unexpected = input.Args.Keys.FirstOrDefault(name => !allowed.Contains(name, StringComparer.Ordinal));
        if (unexpected is not null)
            throw new ArgumentException($"Step {step} cannot use '{unexpected}' for its selected action.");
    }

    private static string ResolveCurrentName(
        string name,
        IDictionary<string, string> renamedSheets)
    {
        var current = name;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (visited.Add(current) && renamedSheets.TryGetValue(current, out var renamed))
            current = renamed;
        return current;
    }
}
