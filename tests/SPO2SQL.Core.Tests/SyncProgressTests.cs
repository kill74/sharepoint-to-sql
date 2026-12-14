using FluentAssertions;
using SPO2SQL.Configuration;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class SyncProgressTests
{
    [Theory]
    [InlineData(0, 0, 0.0)]
    [InlineData(0, 4, 0.0)]
    [InlineData(1, 4, 0.25)]
    [InlineData(3, 12, 0.25)]
    [InlineData(4, 4, 1.0)]
    [InlineData(5, 4, 1.0)] // clamped
    public void Fraction_IsCompletedOverTotalClamped(int completed, int total, double expected)
    {
        new SyncProgress(completed, total, "Invoices").Fraction.Should().BeApproximately(expected, 1e-9);
    }
}
