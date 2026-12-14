using FluentAssertions;
using SPO2SQL.Configuration;
using Xunit;

namespace SPO2SQL.Console.Tests;

public class TerminalProgressWriterTests
{
    [Fact]
    public void Report_WritesLineAndPadsWhenShrinking()
    {
        var writer = new StringWriter();
        var progress = new TerminalProgress(writer);

        progress.Report(new SyncProgress(11, 12, "AveryLongListName"));
        int afterFirst = writer.ToString().Length;
        progress.Report(new SyncProgress(12, 12, null));
        progress.Complete();

        string output = writer.ToString();
        output.Should().Contain("Syncing AveryLongListName…");
        output.Should().Contain("(11/12 lists)");
        output.Should().Contain("(12/12 lists)");
        // Second (shorter) line padded with spaces, then cleared on Complete.
        output.Should().Contain(new string(' ', 5));
        output.Length.Should().BeGreaterThan(afterFirst);
    }

    [Fact]
    public void Report_AfterDispose_IsNoOp()
    {
        var writer = new StringWriter();
        var progress = new TerminalProgress(writer);
        progress.Report(new SyncProgress(0, 2, "Invoices"));
        progress.Dispose();
        int lengthAfterDispose = writer.ToString().Length;

        progress.Report(new SyncProgress(1, 2, "Invoices"));

        writer.ToString().Length.Should().Be(lengthAfterDispose);
    }

    [Fact]
    public void Report_WithThrowingWriter_DoesNotThrow()
    {
        var progress = new TerminalProgress(new ThrowingWriter());

        Action act = () => progress.Report(new SyncProgress(0, 1, "Invoices"));

        act.Should().NotThrow();
    }

    private sealed class ThrowingWriter : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void Write(string? value) => throw new IOException("terminal gone");
    }
}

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
