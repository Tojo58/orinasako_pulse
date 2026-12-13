using System.Management;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orinasako.Pulse.Core;

namespace Orinasako.Pulse.Service;

public sealed class PulseMonitorService(
    IStorageCollector collector,
    PulseRuntimeState state,
    ILogger<PulseMonitorService> logger) : BackgroundService
{
    private readonly Channel<byte> _deviceChanges = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private ManagementEventWatcher? _watcher;
    private ManagementEventWatcher? _volumeWatcher;
    private long _changedAtTicks;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await state.InitializeAsync(stoppingToken);
        StartDeviceNotifications();
        await RefreshSafelyAsync(force: true, stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        var tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
        var change = _deviceChanges.Reader.ReadAsync(stoppingToken).AsTask();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var completed = await Task.WhenAny(tick, change);
                if (completed == tick)
                {
                    if (!await tick) break;
                    tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                }
                else
                {
                    await change;
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    while (_deviceChanges.Reader.TryRead(out _)) { }
                    change = _deviceChanges.Reader.ReadAsync(stoppingToken).AsTask();
                    await RefreshSafelyAsync(force: true, stoppingToken,
                        new DateTimeOffset(Interlocked.Read(ref _changedAtTicks), TimeSpan.Zero));
                    continue;
                }
                await RefreshSafelyAsync(force: true, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            StopDeviceNotifications();
        }
    }

    private void StopDeviceNotifications()
    {
        if (!OperatingSystem.IsWindows()) return;
        StopWatcher(_watcher);
        _watcher = null;
        StopWatcher(_volumeWatcher);
        _volumeWatcher = null;
    }

    [SupportedOSPlatform("windows")]
    private static void StopWatcher(ManagementEventWatcher? watcher)
    {
        if (watcher is null) return;
        try { watcher.Stop(); }
        catch (Exception error) when (error is ManagementException or System.Runtime.InteropServices.ExternalException or InvalidOperationException) { }
        try { watcher.Dispose(); }
        catch (Exception error) when (error is ManagementException or System.Runtime.InteropServices.ExternalException or InvalidOperationException) { }
    }

    private void DeviceChanged()
    {
        Interlocked.Exchange(ref _changedAtTicks, DateTimeOffset.UtcNow.UtcTicks);
        _deviceChanges.Writer.TryWrite(1);
    }

    private void StartDeviceNotifications()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            _watcher = new ManagementEventWatcher(new WqlEventQuery(
                "SELECT * FROM Win32_DeviceChangeEvent WHERE EventType = 2 OR EventType = 3"));
            _watcher.EventArrived += (_, _) => DeviceChanged();
            _watcher.Start();
        }
        catch (ManagementException error)
        {
            logger.LogWarning("Windows device-change notifications are unavailable ({Code}); the periodic inventory remains active.", error.ErrorCode);
            _watcher?.Dispose();
            _watcher = null;
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            logger.LogWarning("Windows device-change notifications are unavailable (0x{HResult:X8}); the periodic inventory remains active.", error.HResult);
            _watcher?.Dispose();
            _watcher = null;
        }
        try
        {
            _volumeWatcher = new ManagementEventWatcher(new WqlEventQuery(
                "SELECT * FROM Win32_VolumeChangeEvent WHERE EventType = 2 OR EventType = 3"));
            _volumeWatcher.EventArrived += (_, _) => DeviceChanged();
            _volumeWatcher.Start();
        }
        catch (ManagementException error)
        {
            logger.LogWarning("Windows volume-change notifications are unavailable ({Code}); device notifications remain active.", error.ErrorCode);
            _volumeWatcher?.Dispose();
            _volumeWatcher = null;
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            logger.LogWarning("Windows volume-change notifications are unavailable (0x{HResult:X8}); device notifications remain active.", error.HResult);
            _volumeWatcher?.Dispose();
            _volumeWatcher = null;
        }
    }

    private async Task RefreshSafelyAsync(bool force, CancellationToken token, DateTimeOffset? freshAfter = null)
    {
        try { await state.RefreshAsync(collector, force, freshAfter, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Storage inventory refresh failed ({Type}, 0x{HResult:X8}); cached data is retained.", error.GetType().Name, error.HResult);
        }
    }
}
