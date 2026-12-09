using Orinasako.Pulse.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orinasako.Pulse.Core;
using Orinasako.Pulse.Service;
using Orinasako.Pulse.Contracts;
using System.Text.Json;

if (args.Length == 3 && args[0] == "--filesystem-inventory")
{
    try
    {
        var result = FileSystemInventory.Scan(args[1]);
        await using var output = new FileStream(args[2], FileMode.Truncate, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(output, result, PulseContractJson.Options);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
    { Environment.ExitCode = 1; }
    return;
}

if (args.Length == 3 && args[0] == "--directory-list")
{
    try
    {
        var result = FileSystemInventory.Directories(args[1]);
        await using var output = new FileStream(args[2], FileMode.Truncate, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(output, result, PulseContractJson.Options);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
    { Environment.ExitCode = 1; }
    return;
}

if (args.Length == 3 && args[0] == "--entry-list")
{
    try
    {
        var result = FileSystemInventory.EntryPage(args[1]);
        await using var output = new FileStream(args[2], FileMode.Truncate, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(output, result, PulseContractJson.Options);
    }
    catch (DirectoryNotFoundException) { Environment.ExitCode = 2; }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
    { Environment.ExitCode = 1; }
    return;
}

if (args.Length == 2 && args[0] == "--network-volumes")
{
    try
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var reads = await NetworkVolumeProbe.ReadMappedDrivesAsync(TimeSpan.FromSeconds(5));
        await using var output = new FileStream(args[1], FileMode.Truncate, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(output, reads, PulseContractJson.Options);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
    { Environment.ExitCode = 1; }
    return;
}

var builder = Host.CreateApplicationBuilder(args);
var fileLogger = new PulseFileLoggerProvider();
builder.Logging.AddProvider(fileLogger);
builder.Services.AddWindowsService(options => options.ServiceName = "OrinasakoPulse");
builder.Services.AddSingleton<PulseSessionEvents>();
if (OperatingSystem.IsWindows() && Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
    builder.Services.AddSingleton<IHostLifetime, PulseServiceLifetime>();
builder.Services.AddSingleton(fileLogger);
builder.Services.AddSingleton<MachineIdentityStore>();
builder.Services.AddSingleton<IStorageCollector, WindowsDiskCollector>();
builder.Services.AddSingleton<PulseSnapshotStore>();
builder.Services.AddSingleton<PulseChangeHub>();
builder.Services.AddSingleton<NetworkVolumeScanner>();
builder.Services.AddSingleton<PulseRuntimeState>();
builder.Services.AddSingleton<SystemRuntimeState>();
builder.Services.AddHostedService<SystemMonitorService>();
builder.Services.AddSingleton<ISecretProtector, WindowsDpapiSecretProtector>();
builder.Services.AddSingleton<Orinasako.Pulse.Core.IMachineKeyProtector>(provider =>
    provider.GetRequiredService<ISecretProtector>());
builder.Services.AddSingleton<RemoteConnectionVault>();
builder.Services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
    MaxResponseHeadersLength = 32
})
{ Timeout = Timeout.InfiniteTimeSpan });
builder.Services.AddSingleton<RemoteProtocolClient>();
builder.Services.AddSingleton<RemoteConnectionManager>();
builder.Services.AddHostedService<PulseMonitorService>();
builder.Services.AddHostedService<RemoteSyncService>();
builder.Services.AddSingleton<FileWatchService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<FileWatchService>());
builder.Services.AddHostedService<NamedPipeServer>();
await builder.Build().RunAsync();
