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

}
