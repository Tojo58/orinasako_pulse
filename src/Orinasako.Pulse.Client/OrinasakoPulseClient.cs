using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;
using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Client;

public sealed class OrinasakoPulseException(string code, string message) : IOException(message)
{
    public string Code { get; } = code;
}

/// <summary>Transport-only client for local Orinasako Pulse named-pipe calls.</summary>
public sealed class OrinasakoPulseClient(TimeSpan? defaultTimeout = null)
{
    private readonly TimeSpan _defaultTimeout = defaultTimeout ?? TimeSpan.FromSeconds(10);

    public Task<OrinasakoPulseStatus> GetStatusAsync(CancellationToken token = default) =>
        SendAsync<OrinasakoPulseStatus>(PulseOperation.Status, timeout: _defaultTimeout, token: token);

    public Task<PulseSnapshot> GetInventoryAsync(CancellationToken token = default) =>
        SendAsync<PulseSnapshot>(PulseOperation.Inventory, timeout: _defaultTimeout, token: token);

    public Task<SystemReport> GetSystemReportAsync(CancellationToken token = default) =>
        SendAsync<SystemReport>(PulseOperation.SystemReport, token: token);

    public Task<PulseDisk> GetDiagnosticsAsync(string deviceId, CancellationToken token = default) =>
        SendAsync<PulseDisk>(PulseOperation.Diagnostics, deviceId: deviceId, timeout: _defaultTimeout, token: token);

    public Task<ResolvedStoragePath> ResolvePathAsync(string path, CancellationToken token = default) =>
        SendAsync<ResolvedStoragePath>(PulseOperation.ResolvePath, path: path, timeout: _defaultTimeout, token: token);

    public Task<PulseSnapshot> RefreshAsync(CancellationToken token = default) =>
        SendAsync<PulseSnapshot>(PulseOperation.Refresh, force: true, timeout: TimeSpan.FromSeconds(60), token: token);

    /// <summary>Waits for one change, or returns null after a bounded interval.</summary>
    public Task<PulseChange?> WaitForChangeAsync(int waitSeconds = 15, CancellationToken token = default)
    {
        var seconds = Math.Clamp(waitSeconds, 1, 60);
        return SendNullableAsync<PulseChange>(PulseOperation.Subscribe,
            waitSeconds: seconds, timeout: TimeSpan.FromSeconds(seconds + 5), token: token);
    }

    public async IAsyncEnumerable<PulseChange> SubscribeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var change = await WaitForChangeAsync(30, cancellationToken);
            if (change is not null) yield return change;
        }
    }

    public Task<RemoteConnectionInfo> ConnectAsync(string serverUrl, string enrollmentCode,
        CancellationToken token = default) =>
        SendAsync<RemoteConnectionInfo>(PulseOperation.Connect, serverUrl: serverUrl,
            enrollmentCode: enrollmentCode, timeout: TimeSpan.FromSeconds(45), token: token);

    public Task<RemoteConnectionInfo> ConnectSystemAsync(string serverUrl, string enrollmentCode,
        IReadOnlyList<SystemCategory> categories, CancellationToken token = default, bool includeStorage = false) =>
        SendAsync<RemoteConnectionInfo>(PulseOperation.Connect, serverUrl: serverUrl, enrollmentCode: enrollmentCode,
            timeout: TimeSpan.FromSeconds(45), token: token, systemCategories: categories, allowStorage: includeStorage);

    public Task<IReadOnlyList<RemoteConnectionInfo>> ListConnectionsAsync(CancellationToken token = default) =>
        SendAsync<IReadOnlyList<RemoteConnectionInfo>>(PulseOperation.ConnectionsList, token: token);

    public Task<PulseControlResult> DisconnectAsync(string connectionId, CancellationToken token = default) =>
        SendAsync<PulseControlResult>(PulseOperation.Disconnect, connectionId: connectionId,
            timeout: TimeSpan.FromSeconds(45), token: token);

    public Task<RemoteSyncResult> SynchronizeAsync(CancellationToken token = default) =>
        SendAsync<RemoteSyncResult>(PulseOperation.Sync, timeout: TimeSpan.FromMinutes(2), token: token);

    public Task<IReadOnlyList<string>> GetLogsAsync(int lines = 50, CancellationToken token = default) =>
        SendAsync<IReadOnlyList<string>>(PulseOperation.Logs, logLines: lines, token: token);

    public Task<bool> ConfigureFileWatchesAsync(string consumer, IReadOnlyList<string> roots, CancellationToken token = default) =>
        SendAsync<bool>(PulseOperation.FileWatchConfigure, token: token, fileWatch: new(consumer, roots));
    public Task<IReadOnlyList<FileWatchStatus>> GetFileWatchStatusAsync(string consumer, CancellationToken token = default) =>
        SendAsync<IReadOnlyList<FileWatchStatus>>(PulseOperation.FileWatchStatus, token: token, fileWatch: new(consumer));
    public Task<FileInventoryPage> GetFileInventoryPageAsync(string consumer, string root, long revision, int offset, CancellationToken token = default) =>
        SendAsync<FileInventoryPage>(PulseOperation.FileInventoryPage, token: token, fileWatch: new(consumer, Root: root, Revision: revision, Offset: offset));
    public Task<FileChangePage> GetFileChangesAsync(string consumer, string root, long cursor, CancellationToken token = default) =>
        SendAsync<FileChangePage>(PulseOperation.FileChanges, token: token, fileWatch: new(consumer, Root: root, Cursor: cursor));
    public Task<bool> RefreshFileWatchAsync(string consumer, string root, CancellationToken token = default) =>
        SendAsync<bool>(PulseOperation.FileWatchRefresh, token: token, fileWatch: new(consumer, Root: root));

    public Task<bool> PauseFileVolumeAsync(string consumer, string volumeRoot, CancellationToken token = default) =>
        SendAsync<bool>(PulseOperation.FileWatchPauseVolume, timeout: TimeSpan.FromSeconds(20), token: token,
            fileWatch: new(consumer, Root: volumeRoot));

    private async Task<T> SendAsync<T>(PulseOperation operation, string? deviceId = null, string? path = null,
        bool force = false, int? waitSeconds = null, TimeSpan? timeout = null, CancellationToken token = default,
        string? serverUrl = null, string? enrollmentCode = null, string? connectionId = null, int? logLines = null, IReadOnlyList<SystemCategory>? systemCategories = null, bool? allowStorage = null, FileWatchRequest? fileWatch = null)
    {
        var result = await SendNullableAsync<T>(operation, deviceId, path, force, waitSeconds, timeout, token,
            serverUrl, enrollmentCode, connectionId, logLines, systemCategories, allowStorage, fileWatch);
        return result ?? throw new OrinasakoPulseException("response.empty_payload", "The Orinasako Pulse returned an empty response.");
    }

    // A closed pipe before a complete frame is reported by name, not as a raw end-of-stream exception.
    private static async Task ReadResponseAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        try { await stream.ReadExactlyAsync(buffer, token); }
        catch (EndOfStreamException)
        {
            throw new OrinasakoPulseException("service.connection_closed", "Orinasako Pulse closed the connection without a response.");
        }
    }

    private async Task<T?> SendNullableAsync<T>(PulseOperation operation, string? deviceId = null, string? path = null,
        bool force = false, int? waitSeconds = null, TimeSpan? timeout = null, CancellationToken token = default,
        string? serverUrl = null, string? enrollmentCode = null, string? connectionId = null, int? logLines = null, IReadOnlyList<SystemCategory>? systemCategories = null, bool? allowStorage = null, FileWatchRequest? fileWatch = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Orinasako Pulse named pipes are available only on Windows.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeout ?? _defaultTimeout);
        await using var pipe = new NamedPipeClientStream(".", PulseProtocol.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(budget.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new OrinasakoPulseException("service.unavailable", "Orinasako Pulse service is not available within the connection timeout.");
        }

        var request = new PulseRequest(PulseProtocol.Major, PulseProtocol.Minor, Guid.NewGuid().ToString("N"),
            operation, deviceId, path, force, waitSeconds, serverUrl, enrollmentCode, connectionId, logLines, systemCategories, allowStorage, fileWatch);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, PulseContractJson.Options);
        if (bytes.Length > PulseProtocol.MaxFrameBytes) throw new InvalidDataException("Request exceeds the local IPC frame limit.");
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
        try
        {
            await pipe.WriteAsync(prefix, budget.Token);
            await pipe.WriteAsync(bytes, budget.Token);
            await pipe.FlushAsync(budget.Token);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }

        var lengthBytes = new byte[4];
        await ReadResponseAsync(pipe, lengthBytes, budget.Token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
        if (length is <= 0 or > PulseProtocol.MaxFrameBytes) throw new InvalidDataException("Service response frame size is invalid.");
        var responseBytes = new byte[length];
        await ReadResponseAsync(pipe, responseBytes, budget.Token);
        var response = JsonSerializer.Deserialize<PulseResponse>(responseBytes, PulseContractJson.Options)
            ?? throw new InvalidDataException("Service response JSON is invalid.");
        if (response.ContractMajor != PulseProtocol.Major)
            throw new OrinasakoPulseException("protocol.incompatible_major", "Orinasako Pulse returned an incompatible contract version.");
        if (!response.Ok)
            throw new OrinasakoPulseException(response.ErrorCode ?? "service.error", response.Error ?? "Orinasako Pulse request failed.");
        return PulseContractJson.ReadPayload<T>(response);
    }
}
