using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Service;

internal sealed class RemoteSyncService(
    RemoteConnectionManager connections,
    PulseChangeHub changes,
    ILogger<RemoteSyncService> logger,
    IConfiguration configuration) : BackgroundService
{
    private static readonly TimeSpan Coalescing = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = int.TryParse(configuration["Monitoring:RemoteSyncSeconds"], out var configured) ? Math.Clamp(configured, 30, 86400) : 60;
        var interval = TimeSpan.FromSeconds(seconds);
        var subscription = changes.Subscribe();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var pending = Drain(subscription);
                if (subscription.Overflowed)
                {
                    subscription.Dispose();
                    subscription = changes.Subscribe();
                }
                connections.QueueChanges(pending);
                await SynchronizeAsync(stoppingToken);
                if (await WaitAsync(subscription, interval, stoppingToken))
                    await Task.Delay(Coalescing, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { subscription.Dispose(); }
    }

    private static List<PulseChange> Drain(PulseSubscription subscription)
    {
        var pending = new List<PulseChange>();
        while (subscription.Reader.TryRead(out var change)) pending.Add(change);
        return pending;
    }

    private async Task<bool> WaitAsync(PulseSubscription subscription, TimeSpan interval, CancellationToken stoppingToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var change = subscription.Reader.WaitToReadAsync(wait.Token).AsTask();
        var signals = new List<Task> { change, connections.WaitForRegistrationAsync(wait.Token) };
        if (connections.List().Count > 0) signals.Add(Task.Delay(interval, wait.Token));
        var completed = await Task.WhenAny(signals);
        await wait.CancelAsync();
        stoppingToken.ThrowIfCancellationRequested();
        return completed == change && completed.IsCompletedSuccessfully;
    }

    private async Task SynchronizeAsync(CancellationToken stoppingToken)
    {
        try
        {
            var result = await connections.SynchronizeAsync(stoppingToken);
            if (result.SnapshotsSent + result.EventsSent + result.CommandsProcessed > 0)
                logger.LogDebug("Remote synchronization completed ({Snapshots} snapshots, {Events} events, {Commands} read-only commands).",
                    result.SnapshotsSent, result.EventsSent, result.CommandsProcessed);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Remote synchronization cycle failed ({Type}, 0x{HResult:X8}); it will retry.", error.GetType().Name, error.HResult);
        }
    }
}
