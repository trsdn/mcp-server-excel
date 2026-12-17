namespace Sbroenne.ExcelMcp.Service;

internal static class WorksheetDecisionCandidates
{
    internal const int MaximumTargets = 50;

    internal static IReadOnlyList<string> Actions { get; } =
    [
        "sheet.rename",
        "sheet.copy",
        "sheet.delete",
        "sheet.move"
    ];

    // Benchmarked against the live decision model: bare verbs abstain on paraphrases such as "call the budget sheet ...".
    internal static IReadOnlyDictionary<string, string> DecisionActionDescriptions { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sheet.rename"] = "rename a sheet, e.g. call it or name it something else",
            ["sheet.copy"] = "make a copy (duplicate) of a sheet",
            ["sheet.delete"] = "delete or remove a sheet",
            ["sheet.move"] = "move a sheet to another position in the workbook"
        };

    internal static IReadOnlyDictionary<string, string> CreateTargets(IEnumerable<string?> sheetNames)
    {
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in sheetNames)
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;

            if (targets.TryAdd(name, name) && targets.Count > MaximumTargets)
                throw new ArgumentException(
                    $"Worksheet decisions support at most {MaximumTargets} worksheets. " +
                    "This workbook has more; no decision was requested. Use direct worksheet commands.");
        }

        return targets;
    }
}
