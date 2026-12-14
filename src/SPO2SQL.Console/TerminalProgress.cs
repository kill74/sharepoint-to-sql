using System.Text;
using SPO2SQL.Configuration;

namespace SPO2SQL;

/// <summary>
/// Interactive-terminal progress display: a spinner + "Syncing {list}…" +
/// proportional bar, rewritten in place on each <see cref="SyncProgress"/>
/// report. Only ever constructed when stdout is a real terminal and JSON
/// logging is off — scheduled runs (systemd journal, redirected output,
/// log shippers) pass no progress sink at all and stay byte-identical.
/// Thread-safe: reports arrive from parallel list workers.
/// </summary>
public sealed class TerminalProgress : IProgress<SyncProgress>, IDisposable
{
    private static readonly string[] s_spinnerFrames =
        ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

    private const int BarCells = 24;

    private readonly object _gate = new();
    private readonly TextWriter _writer;
    private int _lastLineLength;
    private bool _disposed;

    public TerminalProgress()
        : this(Console.Out)
    {
    }

    internal TerminalProgress(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
    }

    /// <summary>Formats one progress line (pure; spinner frame is explicit for tests).</summary>
    internal static string FormatLine(SyncProgress progress, int spinnerFrame)
    {
        ArgumentNullException.ThrowIfNull(progress);

        string spinner = s_spinnerFrames[Math.Abs(spinnerFrame) % s_spinnerFrames.Length];
        int filled = (int)Math.Round(progress.Fraction * BarCells);
        var bar = new StringBuilder(BarCells);
        bar.Append('█', filled);
        bar.Append('░', BarCells - filled);

        int percent = (int)Math.Round(progress.Fraction * 100);
        string activity = progress.ActiveList is { Length: > 0 } active
            ? $"Syncing {active}…"
            : "Working…";

        return $"{spinner} {activity}  Progress [{bar}] {percent}% ({progress.CompletedLists}/{progress.TotalLists} lists)";
    }

    public void Report(SyncProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            int frame = (int)((Environment.TickCount64 / 80) % s_spinnerFrames.Length);
            string line = FormatLine(value, frame);
            string padding = line.Length < _lastLineLength
                ? new string(' ', _lastLineLength - line.Length)
                : string.Empty;

            try
            {
                _writer.Write($"\r{line}{padding}");
                _writer.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Cosmetic display only: a broken/closed terminal must never
                // abort or mask a sync.
                return;
            }

            _lastLineLength = Math.Max(line.Length, _lastLineLength);
        }
    }

    /// <summary>Clears the progress line (call before subsequent log output).</summary>
    public void Complete()
    {
        lock (_gate)
        {
            ClearLineNoLock();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            ClearLineNoLock();
            _disposed = true;
        }
    }

    private void ClearLineNoLock()
    {
        if (_lastLineLength > 0)
        {
            try
            {
                _writer.Write($"\r{new string(' ', _lastLineLength)}\r");
                _writer.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Best-effort cosmetic clear; see Report.
            }

            _lastLineLength = 0;
        }
    }
}
