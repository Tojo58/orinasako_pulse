using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Threading.Channels;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Core;

namespace Orinasako.Pulse.Service;

/// <summary>Local administrative subscriptions, durable snapshot and event journal.</summary>
internal sealed class FileWatchService : BackgroundService
{
    private const int SettleMilliseconds = 1500;
    private const long MaximumSettleMilliseconds = 15_000;
    private static readonly TimeSpan PauseDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PauseCompletion = TimeSpan.FromSeconds(12);

    private sealed class Observation : IDisposable
    {
        public readonly object Gate = new();
        public readonly Timer Settle;
        public FileSystemWatcher? Watcher;
        public CancellationTokenSource? Worker;
        public TaskCompletionSource? Running;
        public int Reattach;
        public int Scanning;
        public int Dirty = 1;
        public long FirstTouch;
        public int Failures;
        public bool SessionMissing;

        public Observation(Action wake) => Settle = new Timer(static state => ((Action)state!)(), wake, Timeout.Infinite, Timeout.Infinite);

        public void Dispose()
        {
            lock (Gate)
            {
                Worker?.Cancel();
                Watcher?.Dispose();
                Watcher = null;
            }
            Settle.Dispose();
        }
    }
    private readonly FileWatchStore store;
    private readonly ILogger<FileWatchService> logger;
    private readonly PulseChangeHub changes;
    private readonly PulseSessionEvents sessions;
    private readonly ConcurrentDictionary<(string Consumer, string Root), Observation> observations = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> pausedVolumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<byte> wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly CancellationTokenSource stopping = new();

    public FileWatchService(ILogger<FileWatchService> logger, PulseChangeHub changes, PulseSessionEvents sessions)
    {
        this.logger = logger;
        this.changes = changes;
        this.sessions = sessions;
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OrinasakoPulse");
        Directory.CreateDirectory(directory);
        store = new(Path.Combine(directory, "filesystem.sqlite"));
    }

    private void Wake() => wake.Writer.TryWrite(1);

    private Observation Observe((string Consumer, string Root) key) => observations.GetOrAdd(key, _ => new(Wake));

    private static string Consumer(FileWatchRequest? request)
    {
        if (request?.Consumer is not { } consumer || !Regex.IsMatch(consumer, "^[a-zA-Z0-9_.-]{1,64}$"))
            throw new InvalidDataException("Invalid filesystem consumer.");
        return consumer;
    }

    private static string Root(FileWatchRequest? request)
    {
        try { return FileSystemInventory.Normalize(request?.Root ?? ""); }
        catch (ArgumentException) { throw new InvalidDataException("Invalid filesystem root."); }
    }

    public bool Configure(FileWatchRequest? request)
    {
        var consumer = Consumer(request);
        if (request?.Roots is null || request.Roots.Count > 32)
            throw new InvalidDataException("At most 32 roots may be registered per consumer.");
        string[] roots;
        try { roots = request.Roots.Select(FileSystemInventory.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(); }
        catch (ArgumentException) { throw new InvalidDataException("Invalid filesystem root."); }
        store.Configure(consumer, roots);
        foreach (var key in observations.Keys.Where(key => key.Consumer == consumer && !roots.Contains(key.Root, StringComparer.OrdinalIgnoreCase)))
            if (observations.TryRemove(key, out var removed)) removed.Dispose();
        Wake();
        return true;
    }
    public IReadOnlyList<FileWatchStatus> Status(FileWatchRequest? request)
    {
        var consumer = Consumer(request);
        return store.Status(consumer).Select(status => Visible(consumer, status)).ToArray();
    }

    private FileWatchStatus Visible(string consumer, FileWatchStatus status)
    {
        if (!observations.TryGetValue((consumer, status.Root), out var observation) ||
            Volatile.Read(ref observation.Dirty) != 0 || Volatile.Read(ref observation.Scanning) != 0)
            return status with { Complete = false };
        return status;
    }
    public FileInventoryPage Page(FileWatchRequest? request)
    {
        if (request is null || request.Offset is < 0 or > FileSystemInventory.MaxEntries || request.Revision < 0)
            throw new InvalidDataException("Invalid inventory cursor.");
        var consumer = Consumer(request);
        var page = store.Page(consumer, Root(request), request.Revision, request.Offset);
        return page with { Status = Visible(consumer, page.Status) };
    }
    public FileChangePage Changes(FileWatchRequest? request)
    {
        if (request is null || request.Cursor < 0) throw new InvalidDataException("Invalid journal cursor.");
        return store.Changes(Consumer(request), Root(request), request.Cursor);
    }
    public bool Refresh(FileWatchRequest? request)
    {
        var consumer = Consumer(request);
        var root = Root(request);
        var watch = store.All().SingleOrDefault(w => w.Consumer == consumer && w.Root.Equals(root, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Filesystem root is not registered.");
        Interlocked.Exchange(ref Observe((watch.Consumer, watch.Root)).Dirty, 1);
        Wake();
        return true;
    }

    private bool Paused(string root)
    {
        var volume = Path.GetPathRoot(root);
        return volume is not null && pausedVolumes.TryGetValue(volume, out var until) && until > DateTimeOffset.UtcNow;
    }

    public async Task<bool> PauseVolumeAsync(FileWatchRequest? request, CancellationToken token)
    {
        _ = Consumer(request);
        var root = Root(request);
        if (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != Path.DirectorySeparatorChar)
            throw new InvalidDataException("A drive root is required for a removal pause.");
        pausedVolumes[root] = DateTimeOffset.UtcNow.Add(PauseDuration);
        _ = Task.Delay(PauseDuration, stopping.Token).ContinueWith(_ => Wake(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        var running = new List<Task>();
        foreach (var observation in observations.Where(pair => string.Equals(Path.GetPathRoot(pair.Key.Root), root, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value))
        {
            lock (observation.Gate)
            {
                Interlocked.Exchange(ref observation.Dirty, 1);
                observation.Worker?.Cancel();
                observation.Watcher?.Dispose();
                observation.Watcher = null;
                if (observation.Running is { } work) running.Add(work.Task);
            }
        }
        await Task.WhenAll(running).WaitAsync(PauseCompletion, token);
        return true;
    }

    private void DevicesChanged()
    {
        foreach (var (key, observation) in observations)
        {
            var attached = observation.Watcher is not null;
            var present = FileSystemInventory.IsNetwork(key.Root) || Directory.Exists(key.Root);
            if (attached == present) continue;
            Interlocked.Exchange(ref observation.Reattach, 1);
            Interlocked.Exchange(ref observation.Dirty, 1);
        }
        Wake();
    }

    private void NetworkChanged(object? sender, EventArgs arguments)
    {
        foreach (var (key, observation) in observations)
        {
            if (!FileSystemInventory.IsNetwork(key.Root)) continue;
            Interlocked.Exchange(ref observation.Reattach, 1);
            Interlocked.Exchange(ref observation.Dirty, 1);
        }
        Wake();
    }

    private async Task ForwardDeviceChangesAsync(PulseSubscription subscription, CancellationToken token)
    {
        try
        {
            await foreach (var change in subscription.Reader.ReadAllAsync(token))
                if (change.Kind is PulseChangeKind.DeviceArrived or PulseChangeKind.DeviceRemoved or PulseChangeKind.MetricsChanged)
                    DevicesChanged();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        if (subscription.Overflowed && !token.IsCancellationRequested) DevicesChanged();
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var registration = token.Register(stopping.Cancel);
        sessions.Available += Wake;
        NetworkChange.NetworkAddressChanged += NetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
        var subscription = changes.Subscribe();
        var devices = ForwardDeviceChangesAsync(subscription, token);
        try
        {
            do
            {
                while (wake.Reader.TryRead(out _)) { }
                if (subscription.Overflowed)
                {
                    await devices;
                    subscription.Dispose();
                    subscription = changes.Subscribe();
                    devices = ForwardDeviceChangesAsync(subscription, token);
                }
                await ReconcileAsync(token);
            }
            while (await wake.Reader.WaitToReadAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            sessions.Available -= Wake;
            NetworkChange.NetworkAddressChanged -= NetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
            subscription.Dispose();
            await devices;
        }
    }

    private async Task ReconcileAsync(CancellationToken token)
    {
        foreach (var pause in pausedVolumes.Where(pair => pair.Value <= DateTimeOffset.UtcNow).ToArray())
            pausedVolumes.TryRemove(pause.Key, out _);
        var watches = store.All();
        var keys = watches.Select(w => (w.Consumer, w.Root)).ToHashSet();
        foreach (var key in observations.Keys)
            if (!keys.Contains(key) && observations.TryRemove(key, out var old)) old.Dispose();
        var due = new List<(FileWatchStore.Watch Watch, Observation Observation)>();
        foreach (var watch in watches)
        {
            var observation = Observe((watch.Consumer, watch.Root));
            if (Paused(watch.Root)) continue;
            lock (observation.Gate)
            {
                if (Interlocked.Exchange(ref observation.Reattach, 0) != 0)
                {
                    observation.Watcher?.Dispose();
                    observation.Watcher = null;
                }
                if (observation.Watcher is null) Attach(watch.Root, observation);
            }
            if (Interlocked.Exchange(ref observation.Dirty, 0) != 0)
            {
                Interlocked.Exchange(ref observation.FirstTouch, 0);
                Volatile.Write(ref observation.Scanning, 1);
                due.Add((watch, observation));
            }
        }
        if (due.Count == 0) return;
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token },
            async (item, ct) => await ScanAsync(item.Watch, item.Observation, ct));
    }

    private async Task ScanAsync(FileWatchStore.Watch watch, Observation observation, CancellationToken ct)
    {
        using var worker = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (observation.Gate)
        {
            if (Paused(watch.Root))
            {
                Interlocked.Exchange(ref observation.Dirty, 1);
                Volatile.Write(ref observation.Scanning, 0);
                return;
            }
            observation.Worker = worker;
            observation.Running = running;
        }
        try
        {
            var upper = UsnCheckpoint.Read(watch.Root);
            FileInventory? scanned = null;
            var failed = false;
            try { scanned = await FileInventoryWorker.ScanAsync(watch.Root, worker.Token); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (worker.IsCancellationRequested)
            { Interlocked.Exchange(ref observation.Dirty, 1); return; }
            catch (Exception error)
            {
                failed = true;
                logger.LogWarning("Filesystem inventory unavailable ({Type}).", error.GetType().Name);
            }
            if (scanned is null && !failed && !observation.SessionMissing)
            {
                observation.SessionMissing = true;
                logger.LogInformation("No active Windows user session; filesystem inventory is paused until one is available.");
            }
            else if (scanned is not null && observation.SessionMissing)
            {
                observation.SessionMissing = false;
                logger.LogInformation("Windows user session available; filesystem inventory resumed.");
            }
            if (scanned is null) Interlocked.Exchange(ref observation.Dirty, 1);
            if (failed) Retry(observation);
            else observation.Failures = 0;
            var inventory = scanned ?? new FileInventory(watch.Root, false, [], [watch.Root]);
            if (worker.IsCancellationRequested) { Interlocked.Exchange(ref observation.Dirty, 1); return; }
            var changed = false;
            try
            {
                var recovery = inventory.Complete ? UsnCheckpoint.Recover(watch.Root, watch.UsnPosition, upper) : null;
                changed = store.Commit(watch, inventory, recovery);
            }
            catch (Exception error)
            {
                logger.LogWarning("Filesystem journal commit failed ({Type}).", error.GetType().Name);
                try { changed = store.Commit(watch, new(watch.Root, false, [], [watch.Root])); }
                catch (Exception) { Retry(observation); }
            }
            if (changed) changes.Publish(new PulseChange(PulseChangeKind.FileWatchChanged, watch.Root, null, null, DateTimeOffset.UtcNow));
        }
        finally
        {
            lock (observation.Gate)
            {
                observation.Worker = null;
                observation.Running = null;
            }
            Volatile.Write(ref observation.Scanning, 0);
            running.TrySetResult();
        }
    }

    private static void Retry(Observation observation)
    {
        Interlocked.Exchange(ref observation.Dirty, 1);
        var failures = Math.Min(++observation.Failures, 6);
        try { observation.Settle.Change(TimeSpan.FromSeconds(15 << failures), Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    private static void Touched(Observation observation)
    {
        Interlocked.Exchange(ref observation.Dirty, 1);
        var now = Environment.TickCount64;
        var first = Interlocked.CompareExchange(ref observation.FirstTouch, now, 0);
        try
        {
            observation.Settle.Change(first != 0 && now - first >= MaximumSettleMilliseconds ? 0 : SettleMilliseconds, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    private static void Attach(string root, Observation observation)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            if (!Directory.Exists(root)) return;
            watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Created += (_, _) => Touched(observation); watcher.Deleted += (_, _) => Touched(observation);
            watcher.Changed += (_, _) => Touched(observation); watcher.Renamed += (_, _) => Touched(observation);
            watcher.Error += (_, _) => { Interlocked.Exchange(ref observation.Reattach, 1); Touched(observation); };
            watcher.EnableRaisingEvents = true;
            observation.Watcher = watcher;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { watcher?.Dispose(); }
    }

    private int disposed;

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        base.Dispose();
        stopping.Cancel();
        stopping.Dispose();
        foreach (var item in observations.Values) item.Dispose();
        store.Dispose();
    }
}
