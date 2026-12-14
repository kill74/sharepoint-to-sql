namespace SPO2SQL;

/// <summary>
/// Carries the synchronization outcome from the hosted service to the process
/// entry point. <see cref="Environment.ExitCode"/> cannot be used here because
/// <c>Main</c> returns an explicit integer, which always wins.
/// </summary>
public sealed class SyncExitCode
{
    /// <summary>Run completed successfully.</summary>
    public const int Success = 0;

    /// <summary>Generic failure (including cancellation).</summary>
    public const int GenericFailure = 1;

    /// <summary>Invalid configuration (options, legacy XML, SQL encryption policy).</summary>
    public const int ConfigurationFailure = 2;

    /// <summary>Startup health checks failed.</summary>
    public const int HealthCheckFailure = 3;

    /// <summary>Sync ran, but one or more lists failed. Successful lists are committed.</summary>
    public const int PartialFailure = 4;

    /// <summary>Another run is already syncing the same list(s); this invocation did no work.</summary>
    public const int AlreadyRunning = 5;

    private int _value;

    public int Value => Volatile.Read(ref _value);

    public void Fail() => Fail(GenericFailure);

    /// <summary>Records the first failure code; subsequent calls are ignored.</summary>
    public void Fail(int exitCode)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(exitCode, 1);
        Interlocked.CompareExchange(ref _value, exitCode, Success);
    }
}
