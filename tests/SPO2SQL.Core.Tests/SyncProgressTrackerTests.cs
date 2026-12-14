using FluentAssertions;
using SPO2SQL.Configuration;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class SyncProgressTrackerTests
{
    [Fact]
    public void StartAndFinish_TrackCountsAndActiveList()
    {
        var tracker = new SyncProgressTracker(totalLists: 3);

        tracker.StartList("Invoices");
        tracker.Snapshot().ActiveList.Should().Be("Invoices");
        tracker.Snapshot().Fraction.Should().Be(0);

        SyncProgress finished = tracker.FinishList("Invoices");

        finished.CompletedLists.Should().Be(1);
        finished.TotalLists.Should().Be(3);
        finished.ActiveList.Should().BeNull();
        finished.Fraction.Should().BeApproximately(1.0 / 3, 1e-9);
    }

    [Fact]
    public void ConcurrentStartFinish_CountsEveryListOnce()
    {
        var tracker = new SyncProgressTracker(totalLists: 100);

        Parallel.For(0, 100, i =>
        {
            string name = $"List{i}";
            tracker.StartList(name);
            tracker.FinishList(name);
        });

        SyncProgress snapshot = tracker.Snapshot();
        snapshot.CompletedLists.Should().Be(100);
        snapshot.ActiveList.Should().BeNull();
        snapshot.Fraction.Should().Be(1);
    }

    [Theory]
    [InlineData(1, 0, 0, "partial")]
    [InlineData(2, 5, 1, "partial")] // failures take precedence over lock-held
    [InlineData(0, 0, 3, "already-running")]
    [InlineData(0, 5, 2, null)] // mixed success + lock-held is a successful run
    [InlineData(0, 3, 0, null)]
    [InlineData(0, 0, 0, null)]
    public void ResolveOutcome_MapsCountsToRunOutcome(int failed, int succeeded, int lockHeld, string? expected)
    {
        RefreshSQLLists.ResolveOutcome(failed, succeeded, lockHeld).Should().Be(expected);
    }
}
