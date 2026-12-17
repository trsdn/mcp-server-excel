using System.Text.Json;
using LocalDecisions;
using Sbroenne.ExcelMcp.Core.Commands.Range;

namespace Sbroenne.ExcelMcp.Service;

internal static class AllowedWorkbookAction
{
    internal const string Help =
        "1-20 approved {label,action,args} objects. Only the goal, unique public labels, actions and completion history go to the model. " +
        "Use range.get-values (sheetName, rangeAddress), range.set-values (also values), range.set-number-format (also formatCode), " +
        "table.read (tableName) or table.toggle-totals (also showTotals boolean). " +
        "Use each action at most once per target. Use one A1 cell or rectangle and literal 2D arrays (up to 10,000 cells); no formulas, files or overwrite options.";

    private const int MaxCells = 10_000;

    internal static ServiceRequest CreateRequest(AllowedAction operation, string sessionId, HashSet<string> targets)
    {
        var args = operation.Args;
        switch (operation.Action)
        {
            case "range.get-values":
                operation.RequireArguments("sheetName", "rangeAddress");
                ValidateRange(args, operation.Action, targets);
                break;
            case "range.set-values":
                operation.RequireArguments("sheetName", "rangeAddress", "values");
                if (ValidateRange(args, operation.Action, targets) != ValidateMatrix(args.GetProperty("values")))
                    throw new ArgumentException("values must match the exact dimensions of rangeAddress.");
                break;
            case "range.set-number-format":
                operation.RequireArguments("sheetName", "rangeAddress", "formatCode");
                ValidateRange(args, operation.Action, targets);
                var format = Text(args, "formatCode");
                if (format.Length > 255 || format.Any(char.IsControl))
                    throw new ArgumentException("Use a number format code of 1-255 printable characters.");
                break;
            case "table.read":
                operation.RequireArguments("tableName");
                ValidateTable(args, operation.Action, targets);
                break;
            case "table.toggle-totals":
                operation.RequireArguments("tableName", "showTotals");
                ValidateTable(args, operation.Action, targets);
                if (args.GetProperty("showTotals").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new ArgumentException("showTotals must be a boolean.");
                break;
            default:
                throw new ArgumentException("Unsupported allowed action. " + Help);
        }

        return new ServiceRequest { Command = operation.Action, SessionId = sessionId, Args = args.GetRawText() };
    }

    private static string Text(JsonElement args, string key)
    {
        var value = args.GetProperty(key);
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException($"{key} must be a non-empty string.");
        return text;
    }

    private static void ValidateTable(JsonElement args, string action, HashSet<string> targets)
    {
        var name = Text(args, "tableName");
        if (name.Length > 255 || !(char.IsLetter(name[0]) || name[0] == '_') ||
            name.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '.')))
            throw new ArgumentException("Use an exact local tableName with letters, digits, underscores or dots.");
        if (!targets.Add($"{action}:{name}"))
            throw new ArgumentException("Use each action at most once per table.");
    }

    private static (int Rows, int Columns) ValidateRange(JsonElement args, string action, HashSet<string> targets)
    {
        var sheet = Text(args, "sheetName");
        if (sheet.Length > 31 || sheet != sheet.Trim() || sheet[0] == '\'' || sheet[^1] == '\'' ||
            sheet.Any(c => char.IsControl(c) || "[]!:\\/*?".Contains(c)))
            throw new ArgumentException("Use an exact local sheetName.");

        var address = Text(args, "rangeAddress");
        var cells = address.Split(':', 2);
        if (address.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (':' or '$')) ||
            !RangeHelpers.TryParseCellReference(cells[0], out var left, out var top) ||
            !RangeHelpers.TryParseCellReference(cells[^1], out var right, out var bottom) ||
            right < left || bottom < top || (long)(bottom - top + 1) * (right - left + 1) > MaxCells)
            throw new ArgumentException("rangeAddress must be one unqualified A1 cell or rectangle of at most 10,000 cells.");
        if (!targets.Add(FormattableString.Invariant($"{action}:{sheet}:{left}:{top}:{right}:{bottom}")))
            throw new ArgumentException("Use each action at most once per range.");
        return (bottom - top + 1, right - left + 1);
    }

    private static (int Rows, int Columns) ValidateMatrix(JsonElement matrix)
    {
        const string Error = "Use a nonempty rectangular 2D array of at most 10,000 literal values.";
        if (matrix.ValueKind != JsonValueKind.Array || matrix.GetArrayLength() == 0 ||
            matrix[0].ValueKind != JsonValueKind.Array || matrix[0].GetArrayLength() == 0)
            throw new ArgumentException(Error);
        var rows = matrix.GetArrayLength();
        var columns = matrix[0].GetArrayLength();
        if ((long)rows * columns > MaxCells)
            throw new ArgumentException(Error);
        foreach (var row in matrix.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != columns)
                throw new ArgumentException(Error);
            foreach (var cell in row.EnumerateArray())
            {
                if (cell.ValueKind is JsonValueKind.True or JsonValueKind.False ||
                    cell.ValueKind == JsonValueKind.Number && cell.TryGetDouble(out var number) && double.IsFinite(number))
                    continue;
                if (cell.ValueKind == JsonValueKind.String && cell.GetString() is { Length: <= 32767 } text &&
                    !text.Contains('\0') && text.TrimStart() is not ['=' or '+' or '-' or '@', ..])
                    continue;
                throw new ArgumentException("Use literal text, finite numbers or booleans only. Formula-like text is not allowed.");
            }
        }
        return (rows, columns);
    }
}
