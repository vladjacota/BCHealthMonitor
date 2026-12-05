using System.Diagnostics;
using System.Text;

namespace BCHealthMonitor.Services;

public sealed record PowerShellResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Success => !TimedOut && ExitCode == 0;

    /// <summary>NAV/BC management cmdlets need local admin rights; retrying won't help.</summary>
    public bool AccessDenied => StdErr.Contains("Access is denied", StringComparison.OrdinalIgnoreCase);
}

public interface IPowerShellRunner
{
    /// <summary>
    /// Runs a Windows PowerShell script. Each entry in <paramref name="parameters"/> is exposed to the script as
    /// the environment variable <c>BCHM_&lt;key&gt;</c>; never paste configuration values into script text.
    /// </summary>
    Task<PowerShellResult> RunAsync(
        string script,
        IReadOnlyDictionary<string, string>? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}

public sealed class PowerShellRunner : IPowerShellRunner
{
    public const string ParameterPrefix = "BCHM_";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly ILogger<PowerShellRunner> _logger;

    public PowerShellRunner(ILogger<PowerShellRunner> logger)
    {
        _logger = logger;
    }

    public async Task<PowerShellResult> RunAsync(
        string script,
        IReadOnlyDictionary<string, string>? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? DefaultTimeout;

        // Script goes through a file (no command-line escaping); UTF-8 with BOM so Windows PowerShell 5.1 reads it right.
        var scriptFile = Path.Combine(Path.GetTempPath(), $"bchm-{Guid.NewGuid():N}.ps1");
        await File.WriteAllTextAsync(scriptFile, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptFile })
            {
                startInfo.ArgumentList.Add(arg);
            }
            if (parameters != null)
            {
                foreach (var (key, value) in parameters)
                {
                    startInfo.Environment[ParameterPrefix + key] = value;
                }
            }

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            // Read both pipes concurrently: reading one to the end first deadlocks when the other fills up.
            var stdOutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stdErrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                timedOut = true;
                _logger.LogWarning("PowerShell script timed out after {Timeout} and was killed", effectiveTimeout);
            }

            // Pipes close once the process tree is gone.
            var stdOut = await stdOutTask;
            var stdErr = await stdErrTask;
            var exitCode = timedOut ? -1 : process.ExitCode;

            return new PowerShellResult(exitCode, stdOut, stdErr, timedOut);
        }
        finally
        {
            try { File.Delete(scriptFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Could not kill PowerShell process (already exited?)");
        }
    }
}
