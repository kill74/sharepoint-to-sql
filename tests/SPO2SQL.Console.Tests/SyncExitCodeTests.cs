using FluentAssertions;
using Xunit;

namespace SPO2SQL.Console.Tests;

public class SyncExitCodeTests
{
    [Fact]
    public void NewInstance_DefaultsToSuccess()
    {
        new SyncExitCode().Value.Should().Be(0);
    }

    [Fact]
    public void Fail_SetsExitCodeToOne()
    {
        var exitCode = new SyncExitCode();

        exitCode.Fail();

        exitCode.Value.Should().Be(1);
    }

    [Fact]
    public void Fail_IsIdempotent()
    {
        var exitCode = new SyncExitCode();

        exitCode.Fail();
        exitCode.Fail();

        exitCode.Value.Should().Be(1);
    }

    [Theory]
    [InlineData(SyncExitCode.ConfigurationFailure, 2)]
    [InlineData(SyncExitCode.HealthCheckFailure, 3)]
    [InlineData(SyncExitCode.PartialFailure, 4)]
    [InlineData(SyncExitCode.AlreadyRunning, 5)]
    public void Fail_WithSpecificCode_SetsThatCode(int code, int expected)
    {
        var exitCode = new SyncExitCode();

        exitCode.Fail(code);

        exitCode.Value.Should().Be(expected);
    }

    [Fact]
    public void Fail_WithZero_Throws()
    {
        var exitCode = new SyncExitCode();

        Action act = () => exitCode.Fail(0);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Fail_FirstCodeWins()
    {
        var exitCode = new SyncExitCode();

        exitCode.Fail(SyncExitCode.PartialFailure);
        exitCode.Fail(SyncExitCode.GenericFailure);

        exitCode.Value.Should().Be(SyncExitCode.PartialFailure);
    }
}
