using Orinasako.Pulse.Transport;
using System.Text.Json;
using System.Threading.Channels;
using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Service;

public sealed class PulseSubscription : IDisposable
{
    private const int Capacity = 512;
    private readonly PulseChangeHub _hub;
    private readonly Channel<PulseChange> _channel = Channel.CreateBounded<PulseChange>(new BoundedChannelOptions(Capacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait
    });
    private int _overflowed;

    internal PulseSubscription(PulseChangeHub hub) => _hub = hub;

    public ChannelReader<PulseChange> Reader => _channel.Reader;
    public bool Overflowed => Volatile.Read(ref _overflowed) == 1;

    internal bool TryDeliver(PulseChange change)
    {
        if (_channel.Writer.TryWrite(change)) return true;
        Interlocked.Exchange(ref _overflowed, 1);
        _channel.Writer.TryComplete();
        return false;
    }

    public void Dispose()
    {
        _hub.Remove(this);
        _channel.Writer.TryComplete();
    }
}

public sealed class PulseChangeHub
{
    private readonly object _gate = new();
    private PulseSubscription[] _subscribers = [];

    public int Subscribers => Volatile.Read(ref _subscribers).Length;

    public void Publish(PulseChange change)
    {
        foreach (var subscriber in Volatile.Read(ref _subscribers))
            if (!subscriber.TryDeliver(change)) Remove(subscriber);
    }

    public PulseSubscription Subscribe()
    {
        var subscription = new PulseSubscription(this);
        lock (_gate) Volatile.Write(ref _subscribers, _subscribers.Append(subscription).ToArray());
        return subscription;
    }

    internal void Remove(PulseSubscription subscription)
    {
        lock (_gate)
        {
            if (Array.IndexOf(_subscribers, subscription) < 0) return;
            Volatile.Write(ref _subscribers, Array.FindAll(_subscribers, item => !ReferenceEquals(item, subscription)));
        }
    }

    public async Task<PulseChange?> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var subscription = Subscribe();
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try { return await subscription.Reader.ReadAsync(timeoutSource.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (ChannelClosedException) { return null; }
    }
}

public sealed class PulseSnapshotStore(ISecretProtector protector, string? path = null)
{
    private const long MaximumSnapshotBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = PulseContractJson.Options;
    private readonly string _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OrinasakoPulse", "snapshot.json");

    public async Task<PulseSnapshot?> ReadAsync(CancellationToken token)
    {
        if (!File.Exists(_path)) return null;
        try
        {
            if (new FileInfo(_path).Length is <= 0 or > MaximumSnapshotBytes) return null;
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory, token);
            if (memory.Length > MaximumSnapshotBytes) return null;
            var ciphertext = memory.ToArray();
            var plaintext = protector.Unprotect(ciphertext);
            try { return JsonSerializer.Deserialize<PulseSnapshot>(plaintext, Json); }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(ciphertext);
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    public async Task WriteAsync(PulseSnapshot snapshot, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temp = _path + ".tmp";
        var plaintextSnapshot = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        if (plaintextSnapshot.Length > MaximumSnapshotBytes)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintextSnapshot);
            throw new InvalidDataException("Storage snapshot exceeds the configured size limit.");
        }
        var ciphertext = protector.Protect(plaintextSnapshot);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintextSnapshot);
        try
        {
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(ciphertext, token);
                await stream.FlushAsync(token);
            }
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(ciphertext);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

public sealed class PulseRuntimeState(PulseSnapshotStore store, PulseChangeHub changes, NetworkVolumeScanner networkVolumes)
{
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private PulseSnapshot? _snapshot;
    private string? _lastError;
    private DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastRefreshAt;

    public PulseSnapshot? Snapshot => Volatile.Read(ref _snapshot);
    public string? LastError => Volatile.Read(ref _lastError);
    public DateTimeOffset StartedAt => _startedAt;
    public DateTimeOffset LastRefreshAt => _lastRefreshAt;

    public async Task InitializeAsync(CancellationToken token)
    {
        _startedAt = DateTimeOffset.UtcNow;
        _snapshot = await store.ReadAsync(token);
    }

    public Task<PulseSnapshot> RefreshAsync(Orinasako.Pulse.Core.IStorageCollector collector,
        bool force, CancellationToken token) => RefreshAsync(collector, force, null, token);

    public async Task<PulseSnapshot> RefreshAsync(Orinasako.Pulse.Core.IStorageCollector collector,
        bool force, DateTimeOffset? freshAfter, CancellationToken token)
    {
        await _refreshGate.WaitAsync(token);
        try
        {
            if (!force && Snapshot is { } cached && DateTimeOffset.UtcNow - _lastRefreshAt < TimeSpan.FromMinutes(5)) return cached;
            if (force && Snapshot is { } fresh && DateTimeOffset.UtcNow - _lastRefreshAt < TimeSpan.FromSeconds(10) &&
                (freshAfter is null || _lastRefreshAt >= freshAfter)) return fresh;
            var previous = Snapshot;
            var collected = await collector.CollectAsync(token);
            var next = collected with { Volumes = NetworkVolumes.Merge(collected.Volumes, await networkVolumes.ScanAsync(token)) };
            await store.WriteAsync(next, token);
            Volatile.Write(ref _snapshot, next);
            Volatile.Write(ref _lastError, null);
            _lastRefreshAt = DateTimeOffset.UtcNow;
            PublishChanges(previous, next);
            return next;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Volatile.Write(ref _lastError, $"{error.GetType().Name}: 0x{error.HResult:X8}");
            throw;
        }
        finally { _refreshGate.Release(); }
    }

    public OrinasakoPulseStatus Status(string version) => new(version, PulseProtocol.Major, PulseProtocol.Minor,
        Snapshot is not null, StartedAt, _lastRefreshAt, LastError);

    private static IEnumerable<string> VolumeSignature(PulseSnapshot snapshot, string diskId) =>
        snapshot.Volumes.Where(volume => volume.PhysicalDiskIds.Contains(diskId, StringComparer.Ordinal))
            .OrderBy(volume => volume.Id, StringComparer.Ordinal)
            .Select(volume => JsonSerializer.Serialize(volume, PulseContractJson.Options));

    private void PublishChanges(PulseSnapshot? previous, PulseSnapshot next)
    {
        var oldById = previous?.Disks.ToDictionary(static disk => disk.Id, StringComparer.Ordinal) ?? new Dictionary<string, PulseDisk>(StringComparer.Ordinal);
        var newById = next.Disks.ToDictionary(static disk => disk.Id, StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        foreach (var disk in newById.Values)
        {
            if (!oldById.TryGetValue(disk.Id, out var old))
                changes.Publish(new PulseChange(PulseChangeKind.DeviceArrived, disk.Id, null, disk.Health, now));
            else if (old.Health != disk.Health)
                changes.Publish(new PulseChange(PulseChangeKind.HealthChanged, disk.Id, old.Health, disk.Health, now));
            else if (old.TemperatureC != disk.TemperatureC || old.LifeRemainingPercent != disk.LifeRemainingPercent ||
                !VolumeSignature(previous!, disk.Id).SequenceEqual(VolumeSignature(next, disk.Id)))
                changes.Publish(new PulseChange(PulseChangeKind.MetricsChanged, disk.Id, old.Health, disk.Health, now));
        }
        foreach (var old in oldById.Values)
            if (!newById.ContainsKey(old.Id)) changes.Publish(new PulseChange(PulseChangeKind.DeviceRemoved, old.Id, old.Health, null, now));
    }
}
