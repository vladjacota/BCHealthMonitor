using System.Diagnostics;
using System.Runtime.InteropServices;
using BCHealthMonitor.Configuration;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services;

public interface ISystemMetricsService
{
    Task<double> GetCpuUsagePercentAsync();
    Task<double> GetMemoryUsagePercentAsync();
    Task<(long AvailableMB, long TotalMB)> GetMemoryInfoAsync();
}

/// <summary>
/// System metrics service with background CPU sampling to avoid blocking delays.
/// CPU is sampled every second in the background; GetCpuUsagePercentAsync returns instantly.
/// </summary>
public class SystemMetricsService : ISystemMetricsService, IHostedService, IDisposable
{
    private readonly ILogger<SystemMetricsService> _logger;
    private readonly PerformanceCounter? _cpuCounter;
    private readonly CancellationTokenSource _cts = new();
    private Task? _backgroundTask;
    private double _currentCpuPercent;
    private readonly object _cpuLock = new();
    private bool _disposed;

    public SystemMetricsService(ILogger<SystemMetricsService> logger)
    {
        _logger = logger;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
                _cpuCounter.NextValue(); // the first read only initializes the counter
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to initialize performance counters. Falling back to alternative methods.");
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Starting background CPU sampling");
        _backgroundTask = Task.Run(() => SampleCpuLoop(_cts.Token), cancellationToken);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stopping background CPU sampling");
        _cts.Cancel();
        
        if (_backgroundTask != null)
        {
            try
            {
                await _backgroundTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
        }
    }

    private async Task SampleCpuLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                double cpu;
                if (_cpuCounter != null)
                {
                    cpu = Math.Round(_cpuCounter.NextValue(), 1);
                }
                else
                {
                    cpu = await GetCpuUsageFallbackAsync();
                }

                lock (_cpuLock)
                {
                    _currentCpuPercent = cpu;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error sampling CPU, will retry");
            }

            try
            {
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Returns the latest CPU usage percentage instantly (no blocking delay).
    /// </summary>
    public Task<double> GetCpuUsagePercentAsync()
    {
        lock (_cpuLock)
        {
            return Task.FromResult(_currentCpuPercent);
        }
    }

    private async Task<double> GetCpuUsageFallbackAsync()
    {
        var startTime = DateTime.UtcNow;
        var startCpuUsage = Process.GetCurrentProcess().TotalProcessorTime;

        await Task.Delay(500);

        var endTime = DateTime.UtcNow;
        var endCpuUsage = Process.GetCurrentProcess().TotalProcessorTime;

        var cpuUsedMs = (endCpuUsage - startCpuUsage).TotalMilliseconds;
        var totalMsPassed = (endTime - startTime).TotalMilliseconds;
        var cpuUsageTotal = cpuUsedMs / (Environment.ProcessorCount * totalMsPassed);

        return Math.Round(cpuUsageTotal * 100, 1);
    }

    public Task<double> GetMemoryUsagePercentAsync()
    {
        var (availableMB, totalMB) = GetMemoryInfoSync();
        return Task.FromResult(totalMB > 0 ? Math.Round((double)(totalMB - availableMB) / totalMB * 100, 1) : 0.0);
    }

    public Task<(long AvailableMB, long TotalMB)> GetMemoryInfoAsync() => Task.FromResult(GetMemoryInfoSync());

    private (long AvailableMB, long TotalMB) GetMemoryInfoSync()
    {
        if (ReadMachineMemory() is { } memory)
        {
            return memory;
        }

        // No estimate: 1.1.0 derived "available" from this process's working set, which is not machine memory.
        _logger.LogWarning("Could not read machine memory (GlobalMemoryStatusEx failed)");
        return (0, 0);
    }

    /// <summary>Physical memory of the machine (one cheap system call, no performance counter); null if it fails.</summary>
    public static (long AvailableMB, long TotalMB)? ReadMachineMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
        {
            return null;
        }

        const ulong mb = 1024 * 1024;
        return ((long)(status.AvailPhys / mb), (long)(status.TotalPhys / mb));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    public void Dispose()
    {
        if (!_disposed)
        {
            _cpuCounter?.Dispose();
            _disposed = true;
        }
    }
}
