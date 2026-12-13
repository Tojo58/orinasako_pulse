using Orinasako.Pulse.Transport;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security;
using System.Security.Principal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Core;

namespace Orinasako.Pulse.Service;

internal sealed class NamedPipeServer(
    PulseRuntimeState state,
    FileWatchService files,
    SystemRuntimeState systemState,
    PulseChangeHub changes,
    IStorageCollector collector,
    RemoteConnectionManager remoteConnections,
    PulseFileLoggerProvider fileLogger,
    ILogger<NamedPipeServer> logger) : BackgroundService
{
    private const int MaxClients = 16;
    private const int MaxStreams = 8;
    private const int BufferSize = 64 * 1024;
    private readonly SemaphoreSlim _clientLimit = new(MaxClients, MaxClients);
    private int _streams;
    private static readonly string ServiceVersion = typeof(NamedPipeServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            logger.LogWarning("Named pipe service is available only on Windows.");
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            await _clientLimit.WaitAsync(stoppingToken);
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(stoppingToken);
                var clientPipe = pipe;
                pipe = null;
                _ = HandleAndReleaseAsync(clientPipe, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                pipe?.Dispose();
                _clientLimit.Release();
                break;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ExternalException)
            {
                pipe?.Dispose();
                _clientLimit.Release();
                logger.LogWarning("Named pipe connection failed ({Type}, 0x{HResult:X8}).", error.GetType().Name, error.HResult);
                await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task HandleAndReleaseAsync(NamedPipeServerStream pipe, CancellationToken serviceToken)
    {
        try
        {
            await using (pipe)
            {
                try { await HandleAsync(pipe, serviceToken); }
                catch (Exception error) when (error is not (IOException or JsonException or InvalidDataException or OperationCanceledException)
                                              && !serviceToken.IsCancellationRequested)
                {

                    logger.LogWarning("Named pipe request failed ({Type}, 0x{HResult:X8}).", error.GetType().Name, error.HResult);
                    await TryWriteInternalErrorAsync(pipe, error, serviceToken);
                }

                using var drain = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
                drain.CancelAfter(TimeSpan.FromSeconds(2));
                try { _ = await pipe.ReadAsync(new byte[1], drain.Token); }
                catch (OperationCanceledException) when (!serviceToken.IsCancellationRequested) { }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or OperationCanceledException)
        {
            if (!serviceToken.IsCancellationRequested) logger.LogDebug("Named pipe client request ended ({Type}).", error.GetType().Name);
        }
        finally { _clientLimit.Release(); }
    }

    private static async Task TryWriteInternalErrorAsync(Stream pipe, Exception error, CancellationToken token)
    {
        try
        {
            await WriteFrameAsync(pipe, PulseContractJson.Failure("unavailable", "service.internal_error",
                $"The service could not complete the request ({error.GetType().Name})."), token);
        }
        catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    [SupportedOSPlatform("windows")]
    private NamedPipeServerStream CreatePipe()
    {
        const uint pipeAccessDuplex = 0x00000003;
        const uint fileFlagOverlapped = 0x40000000;
        const uint pipeTypeByte = 0x00000000;
        const uint pipeReadModeByte = 0x00000000;
        const uint pipeWait = 0x00000000;
        const uint rejectRemoteClients = 0x00000008;
        const string sddl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;AU)";

        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var security = new NativeSecurityAttributes
            {
                Length = Marshal.SizeOf<NativeSecurityAttributes>(),
                SecurityDescriptor = descriptor,
                InheritHandle = false
            };
            var handle = CreateNamedPipe($"\\\\.\\pipe\\{PulseProtocol.PipeName}",
                pipeAccessDuplex | fileFlagOverlapped, pipeTypeByte | pipeReadModeByte | pipeWait | rejectRemoteClients,
                MaxClients, BufferSize, BufferSize, 0, ref security);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally { LocalFree(descriptor); }
    }

    [SupportedOSPlatform("windows")]
    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        var requestBytes = await ReadFrameAsync(pipe, token);
        PulseRequest? request;
        try { request = JsonSerializer.Deserialize<PulseRequest>(requestBytes, PulseContractJson.Options); }
        catch (JsonException)
        {
            await WriteFrameAsync(pipe, PulseContractJson.Failure("invalid", "request.invalid_json", "Request JSON is invalid."), token);
            return;
        }
        if (request is null || string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 80)
        {
            await WriteFrameAsync(pipe, PulseContractJson.Failure("invalid", "request.invalid", "Request envelope is invalid."), token);
            return;
        }
        if (request.ContractMajor != PulseProtocol.Major)
        {
            await WriteFrameAsync(pipe, PulseContractJson.Failure(request.RequestId, "protocol.incompatible_major",
                $"Client protocol major {request.ContractMajor} is not supported; service protocol is {PulseProtocol.Major}."), token);
            return;
        }

        if (PulseProtocol.RequiresAdministrator(request.Operation) && !AuthorizedForSensitiveOperation(pipe))
        {
            await WriteFrameAsync(pipe, PulseContractJson.Failure(request.RequestId, "access.administrator_required",
                "Run this Orinasako Pulse command from an elevated Administrator session."), token);
            return;
        }

        if (request.Operation == PulseOperation.Watch)
        {
            await WatchAsync(pipe, request.RequestId, token);
            return;
        }

        PulseResponse response;
        try
        {
            if (request.Operation == PulseOperation.Inventory && state.Snapshot is null)
            {
                await WriteFrameAsync(pipe, PulseContractJson.Failure(request.RequestId, "inventory.not_ready",
                    "The first storage inventory has not completed yet."), token);
                return;
            }
            response = request.Operation switch
            {
                PulseOperation.FileWatchConfigure => PulseContractJson.Success(request.RequestId, files.Configure(request.FileWatch)),
                PulseOperation.FileWatchStatus => PulseContractJson.Success(request.RequestId, files.Status(request.FileWatch)),
                PulseOperation.FileInventoryPage => PulseContractJson.Success(request.RequestId, files.Page(request.FileWatch)),
                PulseOperation.FileChanges => PulseContractJson.Success(request.RequestId, files.Changes(request.FileWatch)),
                PulseOperation.FileWatchPauseVolume => PulseContractJson.Success(request.RequestId,
                    await files.PauseVolumeAsync(request.FileWatch, token)),
                PulseOperation.FileWatchRefresh => PulseContractJson.Success(request.RequestId, files.Refresh(request.FileWatch)),
                PulseOperation.Status => PulseContractJson.Success(request.RequestId, state.Status(ServiceVersion)),
                PulseOperation.Inventory => PulseContractJson.Success(request.RequestId, state.Snapshot),
                PulseOperation.SystemReport => PulseContractJson.Success(request.RequestId, new SystemReport(state.Snapshot, systemState.Snapshot())),
                PulseOperation.Diagnostics => Diagnostics(request),
                PulseOperation.ResolvePath => ResolvePath(request),
                PulseOperation.Refresh => PulseContractJson.Success(request.RequestId,
                    await state.RefreshAsync(collector, request.Force, token)),
                PulseOperation.Subscribe => await SubscribeAsync(request, token),
                PulseOperation.Connect => PulseContractJson.Success(request.RequestId,
                    await ConnectAsync(request, token)),
                PulseOperation.ConnectionsList => PulseContractJson.Success(request.RequestId, remoteConnections.List()),
                PulseOperation.Disconnect => await DisconnectAsync(request, token),
                PulseOperation.Sync => PulseContractJson.Success(request.RequestId,
                    await remoteConnections.SynchronizeAsync(token)),
                PulseOperation.Logs => PulseContractJson.Success(request.RequestId,
                    fileLogger.ReadLast(request.LogLines ?? 50)),
                PulseOperation.Directories => await DirectoriesAsync(request, token),
                PulseOperation.Entries => await EntriesAsync(request, token),
                PulseOperation.StorageMarkerWrite => StorageMarkerWrite(request),
                _ => PulseContractJson.Failure(request.RequestId, "request.unsupported_operation", "Operation is not supported.")
            };
        }
        catch (RemoteProtocolException error)
        {
            response = PulseContractJson.Failure(request.RequestId, error.Code, error.Message);
        }
        catch (InvalidDataException error)
        {
            response = PulseContractJson.Failure(request.RequestId, "request.invalid_argument", error.Message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Storage IPC operation {Operation} failed ({Type}, 0x{HResult:X8}).", request.Operation, error.GetType().Name, error.HResult);
            response = PulseContractJson.Failure(request.RequestId, "service.operation_failed", "The requested storage operation could not be completed.");
        }
        await WriteFrameAsync(pipe, response, token);
    }

    private async Task<RemoteConnectionInfo> ConnectAsync(PulseRequest request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.ServerUrl) || request.ServerUrl.Length > 2048 ||
            string.IsNullOrWhiteSpace(request.EnrollmentCode) || request.EnrollmentCode.Length > 256)
            throw new InvalidDataException("A server address and one-time enrollment code are required.");
        if (request.SystemCategories is { } categories && (categories.Count > 11 || categories.Any(category => !Enum.IsDefined(category))))
            throw new InvalidDataException("Unknown or excessive system categories.");
        if (request.AllowStorage == false && request.SystemCategories is not { Count: > 0 })
            throw new InvalidDataException("At least one collector must be authorized.");
        return await remoteConnections.ConnectAsync(request.ServerUrl, request.EnrollmentCode, token, request.SystemCategories, request.AllowStorage);
    }

    private async Task<PulseResponse> DisconnectAsync(PulseRequest request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.ConnectionId) || request.ConnectionId.Length > 100)
            throw new InvalidDataException("A server connection id is required.");
        await remoteConnections.DisconnectAsync(request.ConnectionId, token);
        return PulseContractJson.Success(request.RequestId, new PulseControlResult(true,
            "The local connection was disabled. Remote revocation is retried automatically if the server is offline."));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int informationClass,
        out int information, int informationLength, out int returnLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);

    [SupportedOSPlatform("windows")]
    private PulseResponse StorageMarkerWrite(PulseRequest request)
    {
        if (request.Path is null || request.Marker is null)
            return PulseContractJson.Failure(request.RequestId, "request.invalid", "Racine et marqueur obligatoires.");
        var snapshot = state.Snapshot;
        if (snapshot is null || !snapshot.Volumes.Any(volume => volume.Kind == PulseVolumeKind.Removable &&
            volume.MountPoints.Contains(request.Path, StringComparer.OrdinalIgnoreCase)))
            return PulseContractJson.Failure(request.RequestId, "storage.not_removable", "Le marquage est réservé à la racine d’un support amovible.");
        try
        {
            StorageMarkerWriter.Write(request.Path, request.Marker.Name, request.Marker.Content);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Storage marker refused ({Type}, 0x{HResult:X8}).", error.GetType().Name, error.HResult);
            return PulseContractJson.Failure(request.RequestId, "storage.marker_refused", "Le marqueur n’a pas pu être écrit sur ce support.");
        }
        return PulseContractJson.Success(request.RequestId, true);
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationInformation = 20;

    [SupportedOSPlatform("windows")]
    private bool CanRunAdministratorOperation(NamedPipeServerStream pipe)
    {
        try
        {
            var elevation = ClientProcessElevation(pipe);
            if (elevation.Elevated) return true;
            logger.LogWarning("Named pipe administrator authorization refused (client process {ProcessId}: {Detail}).",
                elevation.ProcessId, elevation.Detail);
            return false;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Named pipe administrator authorization failed closed ({Type}, 0x{HResult:X8}).",
                error.GetType().Name, error.HResult);
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static (bool Elevated, uint ProcessId, string Detail) ClientProcessElevation(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var processId))
            return (false, 0, $"client process unknown (0x{Marshal.GetLastWin32Error():X8})");
        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero)
            return (false, processId, $"process not readable (0x{Marshal.GetLastWin32Error():X8})");
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out var token))
                return (false, processId, $"token not readable (0x{Marshal.GetLastWin32Error():X8})");
            try
            {
                if (!GetTokenInformation(token, TokenElevationInformation, out var elevated, sizeof(int), out _))
                    return (false, processId, $"elevation not readable (0x{Marshal.GetLastWin32Error():X8})");
                return (elevated != 0, processId, elevated != 0 ? "elevated" : "not elevated");
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    // Explicit Unicode entry point: the default ANSI resolution returned bytes that PtrToStringUni could not read.
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, uint sessionId,
        int infoClass, out IntPtr buffer, out uint bytesReturned);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    private const uint NoActiveConsoleSession = 0xFFFFFFFF;
    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;
    private const uint TokenDuplicate = 0x0002;

    [SupportedOSPlatform("windows")]
    // Sensitive operations belong to the active Windows session user or to an elevated administrator.
    // The pulse CLI asks for elevation for its administrative commands; the service does not require it from the user.
    private bool AuthorizedForSensitiveOperation(NamedPipeServerStream pipe)
    {
        try { if (SameUser(ClientUserSid(pipe), ActiveSessionUserSid())) return true; }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Active session user check failed closed ({Type}, 0x{HResult:X8}).", error.GetType().Name, error.HResult);
        }
        return CanRunAdministratorOperation(pipe);
    }
    internal static bool SameUser(string? callerSid, string? sessionSid) =>
        !string.IsNullOrEmpty(callerSid) && !string.IsNullOrEmpty(sessionSid) &&
        string.Equals(callerSid, sessionSid, StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    private static string? ClientUserSid(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var processId)) return null;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(process, TokenQuery | TokenDuplicate, out var token)) return null;
            try
            {
                using var identity = new WindowsIdentity(token);
                return identity.User?.Value;
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    [SupportedOSPlatform("windows")]
    internal static string? ActiveSessionUserSid()
    {
        var session = WTSGetActiveConsoleSessionId();
        if (session == NoActiveConsoleSession) return null;
        var user = QuerySessionString(session, WtsUserName);
        if (string.IsNullOrEmpty(user)) return null;
        var domain = QuerySessionString(session, WtsDomainName);
        var account = string.IsNullOrEmpty(domain) ? user : domain + "\\" + user;
        try { return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value; }
        catch (IdentityNotMappedException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static string? QuerySessionString(uint session, int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, infoClass, out var buffer, out _)) return null;
        try { return Marshal.PtrToStringUni(buffer); }
        finally { WTSFreeMemory(buffer); }
    }

    private PulseResponse Diagnostics(PulseRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.DeviceId)) throw new InvalidDataException("A device id is required.");
        var disk = state.Snapshot?.Disks.FirstOrDefault(item => item.Id == request.DeviceId);
        return disk is null
            ? PulseContractJson.Failure(request.RequestId, "device.not_found", "The requested device is not in the latest inventory.")
            : PulseContractJson.Success(request.RequestId, disk);
    }

    private async Task<PulseResponse> DirectoriesAsync(PulseRequest request, CancellationToken token)
    {
        string root;
        try { root = FileSystemInventory.Normalize(request.Path ?? ""); }
        catch (ArgumentException) { throw new InvalidDataException("A valid directory path is required."); }
        var directories = await DirectoryListWorker.ScanAsync(root, token);
        return directories is null
            ? PulseContractJson.Failure(request.RequestId, "session.unavailable", "No active Windows user session can list directories.")
            : PulseContractJson.Success(request.RequestId, directories);
    }

    private async Task<PulseResponse> EntriesAsync(PulseRequest request, CancellationToken token)
    {
        string root;
        try { root = FileSystemInventory.Normalize(request.Path ?? ""); }
        catch (ArgumentException) { throw new InvalidDataException("A valid directory path is required."); }
        try
        {
            var page = await EntryListWorker.ScanAsync(root, token);
            return page is null
                ? PulseContractJson.Failure(request.RequestId, "session.unavailable", "No active Windows user session can list entries.")
                : PulseContractJson.Success(request.RequestId, page);
        }
        catch (DirectoryNotFoundException)
        {
            return PulseContractJson.Failure(request.RequestId, "path.not_found", "The requested folder does not exist for the active user.");
        }
    }

    private PulseResponse ResolvePath(PulseRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Path) || request.Path.Length > 32768) throw new InvalidDataException("A local path is required.");
        if (request.Path.StartsWith("\\\\", StringComparison.Ordinal) || request.Path.StartsWith("//", StringComparison.Ordinal))
            return PulseContractJson.Success(request.RequestId, new ResolvedStoragePath(request.Path, true, [], [],
                "Network paths have no local physical-disk SMART mapping; NAS hardware is not queried by this agent."));
        string fullPath;
        try { fullPath = Path.GetFullPath(request.Path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidDataException("The path format is invalid."); }
        var match = state.Snapshot?.Volumes.Where(volume => volume.Kind != PulseVolumeKind.Network &&
                volume.MountPoints.Any(mount => IsPathWithin(fullPath, mount)))
            .OrderByDescending(volume => volume.MountPoints.Max(static mount => mount.Length)).FirstOrDefault();
        return PulseContractJson.Success(request.RequestId, new ResolvedStoragePath(request.Path, false,
            match?.PhysicalDiskIds ?? [], match is null ? [] : [match.Id],
            match is null ? "No local volume mapping is available for this path." : null));
    }

    private async Task<PulseResponse> SubscribeAsync(PulseRequest request, CancellationToken token)
    {
        var seconds = Math.Clamp(request.WaitSeconds ?? 30, 1, 60);
        var change = await changes.WaitAsync(TimeSpan.FromSeconds(seconds), token);
        return PulseContractJson.Success(request.RequestId, change);
    }

    private async Task WatchAsync(Stream pipe, string requestId, CancellationToken token)
    {
        if (Interlocked.Increment(ref _streams) > MaxStreams)
        {
            Interlocked.Decrement(ref _streams);
            await WriteFrameAsync(pipe, PulseContractJson.Failure(requestId, "subscribe.capacity_reached",
                "Too many continuous subscriptions are open."), token);
            return;
        }
        try
        {
            using var subscription = changes.Subscribe();
            using var stream = CancellationTokenSource.CreateLinkedTokenSource(token);
            var closed = CancelWhenClosedAsync(pipe, stream);
            try
            {
                await WriteFrameAsync(pipe, PulseContractJson.Success<PulseChange?>(requestId, null), stream.Token);
                await foreach (var change in subscription.Reader.ReadAllAsync(stream.Token))
                    await WriteFrameAsync(pipe, PulseContractJson.Success<PulseChange?>(requestId, change), stream.Token);
                if (subscription.Overflowed)
                    await WriteFrameAsync(pipe, PulseContractJson.Failure(requestId, "subscribe.overflow",
                        "The subscriber fell behind; reconnect and resynchronize."), stream.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            finally
            {
                await stream.CancelAsync();
                await closed;
            }
        }
        finally { Interlocked.Decrement(ref _streams); }
    }

    private static async Task CancelWhenClosedAsync(Stream pipe, CancellationTokenSource stream)
    {
        try { _ = await pipe.ReadAsync(new byte[1], stream.Token); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        if (!stream.IsCancellationRequested) await stream.CancelAsync();
    }

    private static bool IsPathWithin(string path, string mount)
    {
        var normalizedMount = Path.GetFullPath(mount);
        var normalizedPath = Path.GetFullPath(path);
        if (normalizedPath.Equals(normalizedMount, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = normalizedMount.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedMount : normalizedMount + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var lengthBuffer = new byte[4];
        await stream.ReadExactlyAsync(lengthBuffer, token);
        var length = BitConverter.ToInt32(lengthBuffer);
        if (length is <= 0 or > PulseProtocol.MaxFrameBytes) throw new InvalidDataException("IPC frame size is outside the allowed range.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token);
        return payload;
    }

    internal static byte[] ResponsePayload(PulseResponse response)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(response, PulseContractJson.Options);
        if (payload.Length <= PulseProtocol.MaxFrameBytes) return payload;
        return JsonSerializer.SerializeToUtf8Bytes(PulseContractJson.Failure(response.RequestId, "response.too_large",
            "The response exceeds the local frame limit; request fewer lines or a smaller page."), PulseContractJson.Options);
    }

    private static async Task WriteFrameAsync(Stream stream, PulseResponse response, CancellationToken token)
    {
        var payload = ResponsePayload(response);
        var length = BitConverter.GetBytes(payload.Length);
        await stream.WriteAsync(length, token);
        await stream.WriteAsync(payload, token);
        await stream.FlushAsync(token);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, int maxInstances,
        int outBufferSize, int inBufferSize, uint defaultTimeout, ref NativeSecurityAttributes securityAttributes);
    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string sddl, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
