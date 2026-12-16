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

}
