using System.Diagnostics;
using BCHealthMonitor.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace BCHealthMonitor.Tests;

// Runs real powershell.exe (available on Windows dev machines and the windows-latest CI image).
public class PowerShellRunnerTests
{
    private static readonly PowerShellRunner Runner = new(NullLogger<PowerShellRunner>.Instance);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Run_ReturnsStdoutAndExitCodeZero()
    {
        var result = await Runner.RunAsync("Write-Output 'hello'", timeout: Generous, cancellationToken: Ct);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello", result.StdOut.Trim());
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task Run_ScriptThrows_IsNotSuccess()
    {
        var result = await Runner.RunAsync("$ErrorActionPreference = 'Stop'; throw 'boom'", timeout: Generous, cancellationToken: Ct);

        Assert.False(result.Success);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("boom", result.StdErr);
    }

    [Fact]
    public async Task Run_LargeStderr_DoesNotDeadlock()
    {
        // Regression: stdout was read to the end before stderr, so a full stderr pipe blocked the script forever.
        var script = "1..2000 | ForEach-Object { [Console]::Error.WriteLine(('e' * 100)) }; Write-Output 'done'";

        var result = await Runner.RunAsync(script, timeout: Generous, cancellationToken: Ct);

        Assert.False(result.TimedOut);
        Assert.Equal("done", result.StdOut.Trim());
        Assert.True(result.StdErr.Length > 64 * 1024);
    }

    [Fact]
    public async Task Run_HangingScript_IsKilledAtTimeout()
    {
        var sw = Stopwatch.StartNew();

        var result = await Runner.RunAsync("Start-Sleep -Seconds 120", timeout: TimeSpan.FromSeconds(3), cancellationToken: Ct);

        Assert.True(result.TimedOut);
        Assert.False(result.Success);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Run_ParametersArePassedAsData_NotCode()
    {
        // Regression: instance names were pasted into script text inside single quotes.
        var hostile = "x'; Write-Output 'INJECTED'; '$(Write-Output SUBEXPR)";

        var result = await Runner.RunAsync(
            "Write-Output $env:BCHM_Instance",
            new Dictionary<string, string> { ["Instance"] = hostile },
            Generous,
            Ct);

        Assert.True(result.Success);
        Assert.Equal(hostile, result.StdOut.Trim());
    }

    [Fact]
    public async Task Run_AccessDeniedInStderr_IsFlagged()
    {
        var result = await Runner.RunAsync(
            "[Console]::Error.WriteLine('Get-NAVServerConfiguration : Access is denied. You need to be a member of the local Administrators group'); exit 1",
            timeout: Generous, cancellationToken: Ct);

        Assert.True(result.AccessDenied);
    }

    [Fact]
    public async Task Run_Cancelled_KillsProcess()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Runner.RunAsync("Start-Sleep -Seconds 120", timeout: Generous, cancellationToken: cts.Token));
    }
}
