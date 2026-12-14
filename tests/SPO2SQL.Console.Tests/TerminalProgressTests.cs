using FluentAssertions;
using SPO2SQL.Configuration;
using Xunit;

namespace SPO2SQL.Console.Tests;

public class TerminalProgressTests
{
    [Fact]
    public void FormatLine_WithActiveList_ShowsSpinnerNameBarAndPercent()
    {
        string line = TerminalProgress.FormatLine(new SyncProgress(3, 12, "Invoices"), spinnerFrame: 0);

        line.Should().StartWith("⠋ Syncing Invoices…");
        line.Should().Contain("Progress [██████░░░░░░░░░░░░░░░░░░] 25% (3/12 lists)");
    }

    [Fact]
    public void FormatLine_WithoutActiveList_ShowsWorking()
    {
        string line = TerminalProgress.FormatLine(new SyncProgress(0, 4, null), spinnerFrame: 1);

        line.Should().StartWith("⠙ Working…");
        line.Should().Contain("0% (0/4 lists)");
    }

    [Fact]
    public void FormatLine_Completed_ShowsFullBar()
    {
        string line = TerminalProgress.FormatLine(new SyncProgress(12, 12, "Tasks"), spinnerFrame: 2);

        line.Should().Contain("100% (12/12 lists)");
        line.Should().Contain("████████████████████████");
    }

    [Fact]
    public void FormatLine_FrameIndexWrapsAndToleratesNegative()
    {
        string atTen = TerminalProgress.FormatLine(new SyncProgress(0, 1, "A"), spinnerFrame: 10);
        string atZero = TerminalProgress.FormatLine(new SyncProgress(0, 1, "A"), spinnerFrame: 0);
        string negative = TerminalProgress.FormatLine(new SyncProgress(0, 1, "A"), spinnerFrame: -1);

        atTen.Should().Be(atZero);
        negative.Should().StartWith("⠙");
    }
}
