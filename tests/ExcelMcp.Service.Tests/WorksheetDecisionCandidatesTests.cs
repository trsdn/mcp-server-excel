using System.Text.Json;
using LocalDecisions;
using Sbroenne.ExcelMcp.Generated;
using Xunit;

namespace Sbroenne.ExcelMcp.Service.Tests;

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
[Trait("Layer", "Service")]
[Trait("Feature", "LocalDecision")]
[Trait("RequiresExcel", "false")]
public sealed class WorksheetDecisionCandidatesTests
{
    [Fact]
    public void CreateTargets_PreservesNamesAndSkipsBlankOrDuplicateEntries()
    {
        var targets = WorksheetDecisionCandidates.CreateTargets(
            ["Sales", " ", "Summary", "Sales", null]);

        Assert.Equal(2, targets.Count);
        Assert.Equal("Sales", targets["Sales"]);
        Assert.Equal("Summary", targets["Summary"]);
    }

    [Fact]
    public void CreateTargets_RejectsListsAboveTheBoundWithoutReturningPartialTargets()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            WorksheetDecisionCandidates.CreateTargets(
                Enumerable.Range(0, WorksheetDecisionCandidates.MaximumTargets + 5)
                    .Select(index => $"Sheet{index}")));

        Assert.Contains("at most 50 worksheets", exception.Message);
        Assert.Contains("no decision was requested", exception.Message);
    }

    [Fact]
    public void CreateRunSteps_AppendsJsonStepsWithTheirArgsAfterTextSteps()
    {
        var steps = WorksheetDecisionRun.CreateRunSteps(
            ["delete Summary"],
            WorksheetDecisionPlan.ParseJson("""["move Sales",{"text":"rename Sales","args":{"newName":"FY27"}}]""",
                LocalDecisions.LocalDecision.MaxRunSteps));

        Assert.Equal(["delete Summary", "move Sales", "rename Sales"], steps.Select(step => step.Text));
        Assert.Null(steps[0].Args);
        Assert.Null(steps[1].Args);
        Assert.Equal("FY27", steps[2].Args!.Value.GetProperty("newName").GetString());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(21, 1)]
    [InlineData(1, 201)]
    public void CreateRunSteps_RejectsCountsAndLengthsOutsideTheRunLimits(int count, int length)
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            WorksheetDecisionRun.CreateRunSteps(Enumerable.Repeat(new string('x', length), count), null));

        Assert.Contains("1-20", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseJson_UsesTheRunLimitWhenGiven()
    {
        var steps = Enumerable.Repeat("\"step\"", 20);

        Assert.Equal(20, WorksheetDecisionPlan.ParseJson($"[{string.Join(',', steps)}]",
            LocalDecisions.LocalDecision.MaxRunSteps).Count);
        var exception = Assert.Throws<ArgumentException>(() =>
            WorksheetDecisionPlan.ParseJson($"[{string.Join(',', steps)}]"));
        Assert.Contains("1-10", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("range.get-values", """{"sheetName":"Order details","rangeAddress":"$XFD$1048576"}""")]
    [InlineData("range.set-values", """{"sheetName":"Q1","rangeAddress":"B2:D2","values":[["Code",-2.75,true]]}""")]
    [InlineData("range.set-number-format", """{"sheetName":"Q1","rangeAddress":"C2:C5","formatCode":"0.00%"}""")]
    [InlineData("table.read", """{"tableName":"Orders"}""")]
    [InlineData("table.toggle-totals", """{"tableName":"Orders","showTotals":false}""")]
    public void AllowedAction_BindsOnlyTheApprovedArgumentsToTheCurrentSession(string action, string args)
    {
        using var document = JsonDocument.Parse(args);
        var request = AllowedWorkbookAction.CreateRequest(new AllowedAction("public label", action, document.RootElement), "current", []);

        Assert.Equal("current", request.SessionId);
        Assert.Equal(action, request.Command);
        Assert.True(ServiceRegistry.GetMcpOperation(request.Command)?.RequiresSession);
        Assert.Equal(args, request.Args);
    }

    [Theory]
    [InlineData("session.close", """{"save":true}""")]
    [InlineData("table.list", "{}")]
    [InlineData("table.read", """{"tableName":"Orders","sessionId":"other"}""")]
    [InlineData("table.read", """{"tableName":"Orders","tableName":"Other"}""")]
    [InlineData("table.read", """{"tableName":"[Other.xlsx]Orders"}""")]
    [InlineData("table.toggle-totals", """{"tableName":"Orders","showTotals":"true"}""")]
    [InlineData("table.append", """{"tableName":"Orders","rows":[[1]]}""")]
    [InlineData("range.set-values", """{"sheetName":"Data","rangeAddress":"A1:A2","values":[[1],[2,3]]}""")]
    [InlineData("range.set-values", """{"sheetName":"Data","rangeAddress":"A1","values":[["  =1+2"]]}""")]
    [InlineData("range.set-values", """{"sheetName":"Data","rangeAddress":"A1","values":[[{"text":"bad"}]]}""")]
    [InlineData("range.set-values", """{"sheetName":"Data","rangeAddress":"A1","values":[[1e999]]}""")]
    [InlineData("range.get-values", """{"sheetName":"","rangeAddress":"LocalName"}""")]
    [InlineData("range.get-values", """{"sheetName":"[Other.xlsx]Data","rangeAddress":"A1"}""")]
    [InlineData("range.get-values", """{"sheetName":"Data","rangeAddress":"Other!A1"}""")]
    [InlineData("range.get-values", """{"sheetName":"Data","rangeAddress":"A1,B2"}""")]
    [InlineData("range.get-values", """{"sheetName":"Data","rangeAddress":"XFE1"}""")]
    [InlineData("range.get-values", """{"sheetName":"Data","rangeAddress":"A1:XFD1048576"}""")]
    [InlineData("range.set-values", """{"sheetName":"Data","rangeAddress":"A1","valuesFile":"rows.csv"}""")]
    [InlineData("range.set-values", """{"sheetName":"Data","rangeAddress":"A1","values":[[1]],"overwritePolicy":"allow"}""")]
    [InlineData("range.set-values", """{"sheetName":"Data","rangeAddress":"A1:A2","values":[[1,2]]}""")]
    [InlineData("range.set-number-format", """{"sheetName":"Data","rangeAddress":"A1","formatCode":false}""")]
    public void AllowedAction_RejectsUnapprovedCommandsSelectorsAndValues(string action, string args)
    {
        using var document = JsonDocument.Parse(args);
        var operation = new AllowedAction("public label", action, document.RootElement);

        Assert.Throws<ArgumentException>(() => AllowedWorkbookAction.CreateRequest(operation, "current", []));
    }
}
