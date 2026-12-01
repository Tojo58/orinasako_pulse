using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Core;

public interface IStorageCollector
{
    Task<PulseSnapshot> CollectAsync(CancellationToken cancellationToken);
}

/// <summary>Read-only inventory and protocol queries using Windows storage APIs.</summary>
public sealed class WindowsDiskCollector(MachineIdentityStore identities) : IStorageCollector
{
    private const int MaxPhysicalDiskNumber = 63;
    private static readonly SemaphoreSlim NativeWorkers = new(2, 2);
    private static readonly SemaphoreSlim VolumeWorker = new(1, 1);

    public async Task<PulseSnapshot> CollectAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return new PulseSnapshot(PulseProtocol.Major, PulseProtocol.Minor, DateTimeOffset.UtcNow,
                [], [], [new PulseDiagnostic("platform.unsupported", "Storage hardware collection is available only on Windows.", "platform", DateTimeOffset.UtcNow)]);

        IReadOnlyList<VolumeRead> volumes = [];
        var volumeError = false;
        if (await VolumeWorker.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken))
        {
            var volumeTask = Task.Run(() =>
            {
                try { return ReadVolumes(); }
                finally { VolumeWorker.Release(); }
            }, CancellationToken.None);
            try { volumes = await volumeTask.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken); }
            catch (TimeoutException) { volumeError = true; }
        }
        else volumeError = true;
        var reliability = await Task.Run(WindowsStorageReliability.ReadByDiskNumber, cancellationToken);
        var storage = await ReadStorageIdentityAsync(cancellationToken);
        var tasks = Enumerable.Range(0, MaxPhysicalDiskNumber + 1)
            .Select(number => ReadDiskWithTimeoutAsync(number, reliability.GetValueOrDefault(number), storage.GetValueOrDefault(number), cancellationToken))
            .ToArray();
        var diskResults = await Task.WhenAll(tasks);
        var disks = diskResults.Where(static disk => disk is not null).Cast<PulseDisk>().ToArray();
        var diskIdsByNumber = disks
            .Where(static disk => disk.DeviceNumber.HasValue)
            .ToDictionary(static disk => disk.DeviceNumber!.Value, static disk => disk.Id);
        var resolvedVolumes = volumes.Select(volume => volume.Contract with
        {
            PhysicalDiskIds = volume.DeviceNumbers.Where(diskIdsByNumber.ContainsKey)
                .Select(number => diskIdsByNumber[number]).Distinct(StringComparer.Ordinal).ToArray()
        }).ToArray();
        return new PulseSnapshot(PulseProtocol.Major, PulseProtocol.Minor, DateTimeOffset.UtcNow,
            disks, resolvedVolumes, volumeError
                ? [new PulseDiagnostic("volume.inventory_timeout", "Volume enumeration did not complete within its time budget; physical disk collection continues.", "Windows volume APIs", DateTimeOffset.UtcNow)]
                : []);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<IReadOnlyDictionary<int, StorageWmiDisk>> ReadStorageIdentityAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(StorageIdentityWmi.ReadByDiskNumber, cancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        catch (TimeoutException) { return new Dictionary<int, StorageWmiDisk>(); }
    }

    private async Task<PulseDisk?> ReadDiskWithTimeoutAsync(int number, ReliabilityCounters? reliability,
        StorageWmiDisk? storage, CancellationToken cancellationToken)
    {
        try
        {
            if (!await NativeWorkers.WaitAsync(TimeSpan.FromSeconds(7), cancellationToken))
                return UnavailableDisk(number, reliability, "device.queue_timeout", "Storage query capacity is exhausted by a non-responsive device driver.");
            var worker = Task.Run(() =>
            {
                try { return ReadDisk(number, reliability, storage); }
                finally { NativeWorkers.Release(); }
            }, CancellationToken.None);
            try { return await worker.WaitAsync(TimeSpan.FromSeconds(7), cancellationToken); }
            catch (TimeoutException)
            {
                return UnavailableDisk(number, reliability, "device.timeout", "The storage driver did not answer within 7 seconds.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3 or 21 or 1167)
        {
            // Windows Storage still lists this disk: keep it with its WMI health instead of dropping it silently.
            return reliability?.HealthStatus is null ? null
                : UnavailableDisk(number, reliability, "device.not_ready", $"The storage device did not open (win32 {error.NativeErrorCode}); health comes from Windows Storage.");
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return UnavailableDisk(number, reliability, "device.query_failed", $"Read-only device query failed (0x{error.HResult:X8}).");
        }
    }

    private PulseDisk? ReadDisk(int number, ReliabilityCounters? reliability, StorageWmiDisk? storage)
    {
        using var readHandle = NativeStorageIo.Open($@"\\.\PhysicalDrive{number}");
        var descriptorBytes = NativeStorageIo.QueryProperty(readHandle, 0);
        if (descriptorBytes is null || descriptorBytes.Length < 36)
        {
            return reliability?.HealthStatus is null ? null
                : UnavailableDisk(number, reliability, "device.descriptor_unavailable", "The storage descriptor query returned no data; health comes from Windows Storage.");
        }
        var descriptor = ParseDescriptor(descriptorBytes);
        var capacity = NativeStorageIo.QueryCapacity(readHandle);
        var uniqueIdBytes = NativeStorageIo.QueryProperty(readHandle, 2);
        var identifiers = StorageIdentifierParser.Parse(uniqueIdBytes);
        var uniqueId = identifiers.Count > 0 ? Convert.ToHexString(identifiers[0].Value) : null;
        var rawIdentity = !string.IsNullOrWhiteSpace(descriptor.Serial)
            ? $"serial|{descriptor.Serial}|{descriptor.Vendor}|{descriptor.Model}"
            : uniqueId is not null ? $"device-id|{uniqueId}|{descriptor.Vendor}|{descriptor.Model}" : null;
        var confidence = StorageIdentityBuilder.Confidence(!string.IsNullOrWhiteSpace(descriptor.Serial), uniqueId is not null);
        var diskId = identities.CreateDiskId(rawIdentity ?? $"session|{Environment.MachineName}|{number}|{descriptor.Model}");
        var storageIdentity = StorageIdentityBuilder.Build(new StorageIdentityInput(descriptor.Serial, identifiers, storage), identities);
        var transport = ToTransport(descriptor.BusType);
        var technology = transport == PulseTransport.Nvme ? PulseTechnology.Nvme : PulseTechnology.Unknown;
        var rotationRate = (int?)null;
        var health = reliability?.HealthStatus switch
        {
            "critical" => PulseHealth.Critical,
            "warning" => PulseHealth.Degraded,
            "healthy" => PulseHealth.Healthy,
            _ => PulseHealth.Unknown
        };
        string? healthBasis = reliability?.HealthStatus is { } wmiHealth ? $"Windows Storage MSFT_Disk HealthStatus: {wmiHealth}." : null;
        var temperature = reliability?.TemperatureC;
        var warningTemperature = reliability?.TemperatureMaxC;
        var criticalTemperature = (int?)null;
        var wear = reliability?.WearPercent;
        var life = wear is { } wearValue ? Math.Clamp(100 - wearValue, 0, 100) : (int?)null;
        var spare = (int?)null;
        var spareThreshold = (int?)null;
        var powerHours = reliability?.PowerOnHours?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var cycles = (string?)null;
        var startStopCycles = reliability?.StartStopCycles?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var readErrors = reliability?.ReadErrorsTotal?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var writeErrors = reliability?.WriteErrorsTotal?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var uncorrectable = Combine(reliability?.ReadErrorsUncorrected, reliability?.WriteErrorsUncorrected);
        var mediaErrors = (string?)null;
        var errorLogEntries = (string?)null;
        var readBytes = (string?)null;
        var writtenBytes = (string?)null;
        var smartSupported = (bool?)null;
        var attributes = new List<PulseSmartAttribute>();
        var diagnostics = new List<PulseDiagnostic>();

        if (transport == PulseTransport.Nvme || descriptor.BusType == 17)
        {
            var identify = NativeStorageIo.QueryNvme(readHandle, 19, 1, 1, 4096);
            var nvmeLog = NativeStorageIo.QueryNvme(readHandle, 20, 2, 2, 512);
            if (nvmeLog is not null)
            {
                var parsed = SmartParsers.ParseNvmeHealthLog(nvmeLog, identify ?? []);
                smartSupported = true;
                technology = PulseTechnology.Nvme;
                health = Worse(health, parsed.Health);
                healthBasis = Join(healthBasis, parsed.HealthBasis);
                temperature ??= parsed.TemperatureC;
                warningTemperature ??= parsed.WarningTemperatureC;
                criticalTemperature = parsed.CriticalTemperatureC;
                wear ??= parsed.WearUsedPercent;
                life ??= parsed.LifeRemainingPercent;
                spare = parsed.AvailableSparePercent;
                spareThreshold = parsed.AvailableSpareThresholdPercent;
                powerHours ??= parsed.PowerOnHours;
                cycles ??= parsed.PowerCycleCount;
                mediaErrors = parsed.MediaErrors;
                errorLogEntries = parsed.ErrorLogEntries;
                readBytes = parsed.DataReadBytes;
                writtenBytes = parsed.DataWrittenBytes;
                attributes.AddRange(parsed.Attributes);
            }
            else diagnostics.Add(Diagnostic("nvme.health_unavailable", "The storage driver did not expose the NVMe health log.", "Windows Storage protocol query"));
            if (identify is not null)
            {
                descriptor = descriptor with
                {
                    Serial = null,
                    Vendor = descriptor.Vendor,
                    Model = descriptor.Model ?? DecodeAscii(identify.AsSpan(24, 40)),
                    Firmware = descriptor.Firmware ?? DecodeAscii(identify.AsSpan(64, 8))
                };
            }
        }
        else if (transport is PulseTransport.Ata or PulseTransport.Sata or PulseTransport.Usb or PulseTransport.Raid)
        {
            try
            {
                using var commandHandle = NativeStorageIo.Open($@"\\.\PhysicalDrive{number}", allowReadOnlyCommands: true);
                var identify = NativeStorageIo.QueryAta(commandHandle, 0xEC);
                if (identify is { Length: 512 })
                {
                    var rotationWord = BinaryPrimitives.ReadUInt16LittleEndian(identify.AsSpan(217 * 2, 2));
                    if (rotationWord == 1) { technology = PulseTechnology.Ssd; rotationRate = 0; }
                    else if (rotationWord >= 0x0401) { technology = PulseTechnology.Hdd; rotationRate = rotationWord; }
                    var supported = (BinaryPrimitives.ReadUInt16LittleEndian(identify.AsSpan(82 * 2, 2)) & 1) != 0;
                    var enabled = (BinaryPrimitives.ReadUInt16LittleEndian(identify.AsSpan(85 * 2, 2)) & 1) != 0;
                    smartSupported = supported;
                    if (supported && enabled)
                    {
                        var smart = NativeStorageIo.QueryAta(commandHandle, 0xB0, 0xD0);
                        var thresholds = NativeStorageIo.QueryAta(commandHandle, 0xB0, 0xD1);
                        if (smart is { Length: 512 })
                        {
                            var parsedAttributes = SmartParsers.ParseAtaAttributes(smart, thresholds ?? []);
                            attributes.AddRange(parsedAttributes);
                            var status = NativeStorageIo.QueryAta(commandHandle, 0xB0, 0xDA, hasData: false);
                            bool? exceeded = status is { Length: >= 48 } && status[43] == 0xF4 && status[44] == 0x2C ? true
                                : status is { Length: >= 48 } && status[43] == 0x4F && status[44] == 0xC2 ? false : null;
                            var ataHealth = SmartParsers.AssessAtaHealth(supported, enabled, exceeded, parsedAttributes);
                            health = Worse(health, ataHealth);
                            healthBasis = Join(healthBasis, exceeded switch
                            {
                                true => "ATA SMART RETURN STATUS reports a threshold failure.",
                                false => "ATA SMART RETURN STATUS reports no threshold failure.",
                                _ => supported ? "ATA SMART attributes are available, but the device health status could not be confirmed." : null
                            });
                        }
                        else diagnostics.Add(Diagnostic("ata.smart_unavailable", "ATA SMART READ DATA was not exposed by the driver or bridge.", "ATA pass-through"));
                    }
                }
            }
            catch (Win32Exception error)
            {
                diagnostics.Add(Diagnostic("ata.pass_through_denied", $"Read-only ATA pass-through unavailable (0x{error.NativeErrorCode:X8}).", "ATA pass-through"));
            }
        }

        if (transport is PulseTransport.Scsi or PulseTransport.Sas or PulseTransport.Usb or PulseTransport.Raid)
        {
            try
            {
                using var commandHandle = NativeStorageIo.Open($@"\\.\PhysicalDrive{number}", allowReadOnlyCommands: true);
                var scsi = ReadScsiLogs(commandHandle);
                attributes.AddRange(scsi.Attributes);
                temperature ??= scsi.TemperatureC;
                if (scsi.Health != PulseHealth.Unknown) health = Worse(health, scsi.Health);
                healthBasis = Join(healthBasis, scsi.HealthBasis);
                diagnostics.AddRange(scsi.Diagnostics);
            }
            catch (Win32Exception error)
            {
                diagnostics.Add(Diagnostic("scsi.pass_through_denied", $"Read-only SCSI log queries unavailable (0x{error.NativeErrorCode:X8}).", "SCSI pass-through"));
            }
        }

        var seekPenalty = NativeStorageIo.QueryProperty(readHandle, 7, 16);
        if (technology == PulseTechnology.Unknown && seekPenalty is { Length: >= 9 })
            technology = seekPenalty[8] == 0 ? PulseTechnology.Ssd : PulseTechnology.Hdd;
        if (health == PulseHealth.Unknown && reliability?.HealthStatus is null && smartSupported is false)
            diagnostics.Add(Diagnostic("smart.unsupported", "No health protocol is exposed by the device driver.", "Windows Storage"));

        return new PulseDisk(diskId, confidence, number,
            descriptor.Model ?? $"Physical disk {number}",
            MetricValue(descriptor.Vendor, "STORAGE_DEVICE_DESCRIPTOR"),
            MetricValue(descriptor.Model, "STORAGE_DEVICE_DESCRIPTOR"),
            MetricValue(descriptor.Firmware, "STORAGE_DEVICE_DESCRIPTOR"),
            MetricValue(capacity, "IOCTL_DISK_GET_LENGTH_INFO"), technology, transport,
            MetricValue(rotationRate, "ATA IDENTIFY DEVICE"), health, healthBasis,
            MetricValue(temperature, "NVMe/Windows Storage reliability"),
            MetricValue(warningTemperature, "NVMe identify/Windows Storage reliability"),
            MetricValue(criticalTemperature, "NVMe identify"),
            MetricValue(wear, "NVMe/Windows Storage reliability"), MetricValue(life, "derived from a reported wear percentage"),
            MetricValue(spare, "NVMe health information log"), MetricValue(spareThreshold, "NVMe health information log"),
            MetricValue(powerHours, "NVMe/Windows Storage reliability"), MetricValue(cycles, "NVMe health information log"),
            MetricValue(startStopCycles, "Windows Storage reliability"), Metric<string>.Unsupported("ATA SMART", "Raw encoding is vendor-specific; no generic conversion is asserted."),
            Metric<string>.Unsupported("ATA SMART", "Raw encoding is vendor-specific; no generic conversion is asserted."),
            MetricValue(uncorrectable, "Windows Storage reliability"), MetricValue(readErrors, "Windows Storage reliability"),
            MetricValue(writeErrors, "Windows Storage reliability"), Metric<string>.Unavailable("Windows Storage reliability", "No standard communication-error counter was exposed."),
            MetricValue(mediaErrors, "NVMe health information log"), MetricValue(errorLogEntries, "NVMe health information log"),
            MetricValue(readBytes, "NVMe health information log"), MetricValue(writtenBytes, "NVMe health information log"),
            smartSupported switch { true => Metric<bool>.Available(true, "device protocol"), false => Metric<bool>.Available(false, "device protocol"), _ => Metric<bool>.Unavailable("device protocol") },
            attributes, diagnostics, DateTimeOffset.UtcNow, storageIdentity);
    }

    private PulseDisk UnavailableDisk(int number, ReliabilityCounters? reliability, string code, string message)
    {
        var id = identities.CreateDiskId($"session|{Environment.MachineName}|{number}");
        return new PulseDisk(id, PulseIdentityConfidence.SessionOnly, number, $"Physical disk {number}",
            Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"),
            Metric<long>.Unavailable("device query"), PulseTechnology.Unknown, PulseTransport.Unknown,
            Metric<int>.Unavailable("device query"), reliability?.HealthStatus switch
            { "critical" => PulseHealth.Critical, "warning" => PulseHealth.Degraded, "healthy" => PulseHealth.Healthy, _ => PulseHealth.Unknown },
            null, Metric<int>.Unavailable("device query"), Metric<int>.Unavailable("device query"), Metric<int>.Unavailable("device query"),
            Metric<int>.Unavailable("device query"), Metric<int>.Unavailable("device query"), Metric<int>.Unavailable("device query"),
            Metric<int>.Unavailable("device query"), Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"),
            Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"),
            Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"),
            Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"),
            Metric<string>.Unavailable("device query"), Metric<string>.Unavailable("device query"), Metric<bool>.Unavailable("device query"),
            [], [Diagnostic(code, message, "DeviceIoControl")], DateTimeOffset.UtcNow);
    }

    private IReadOnlyList<VolumeRead> ReadVolumes()
    {
        var volumes = new List<VolumeRead>();
        if (!OperatingSystem.IsWindows()) return volumes;
        var name = new System.Text.StringBuilder(1024);
        var search = FindFirstVolume(name, (uint)name.Capacity);
        if (search != new IntPtr(-1))
        {
            try
            {
                do { volumes.Add(ReadVolume(name.ToString())); }
                while (FindNextVolume(search, name, (uint)name.Capacity));
            }
            finally { FindVolumeClose(search); }
        }
        foreach (var drive in DriveInfo.GetDrives().Where(static drive => drive.DriveType == DriveType.Network))
        {
            volumes.Add(new VolumeRead(identities.CreateVolumeId(drive.Name), drive.Name, null, PulseVolumeKind.Network,
                [drive.Name], null, [], null));
        }
        return volumes;
    }

    private VolumeRead ReadVolume(string volumeName)
    {
        var mountBuffer = new System.Text.StringBuilder(32768);
        var mounts = GetVolumePathNamesForVolumeName(volumeName, mountBuffer, (uint)mountBuffer.Capacity, out _)
            ? mountBuffer.ToString().Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        var root = mounts.FirstOrDefault() ?? volumeName;
        var driveType = GetDriveType(root);
        var kind = driveType switch { 2 => PulseVolumeKind.Removable, 3 => PulseVolumeKind.Local, 4 => PulseVolumeKind.Network, 5 => PulseVolumeKind.Optical, _ => PulseVolumeKind.Unknown };
        var label = new System.Text.StringBuilder(261);
        var fileSystem = new System.Text.StringBuilder(261);
        GetVolumeInformation(root, label, (uint)label.Capacity, out _, out _, out _, fileSystem, (uint)fileSystem.Capacity);
        var capacityAvailable = GetDiskFreeSpaceEx(root, out var freeToCaller, out var total, out _);
        IReadOnlyList<int> diskNumbers = [];
        string? mappingDiagnostic = null;
        try
        {
            using var handle = NativeStorageIo.OpenQuery(volumeName.TrimEnd('\\'));
            diskNumbers = NativeStorageIo.QueryVolumeDiskNumbers(handle);
            if (diskNumbers.Count == 0) mappingDiagnostic = "Physical disk link returned no disk extent.";
        }
        catch (Win32Exception error) { mappingDiagnostic = $"Physical disk link unavailable (win32 {error.NativeErrorCode})."; }
        catch (IOException) { mappingDiagnostic = "Physical disk link unavailable (I/O error)."; }
        catch (UnauthorizedAccessException) { mappingDiagnostic = "Physical disk link unavailable (access denied)."; }
        return new VolumeRead(identities.CreateVolumeId(volumeName), label.ToString(), fileSystem.ToString(), kind, mounts,
            capacityAvailable ? total : null, diskNumbers,
            new VolumeStorageValue(capacityAvailable ? total : null, capacityAvailable ? freeToCaller : null),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes("volume:" + volumeName.ToUpperInvariant()))).ToLowerInvariant(), mappingDiagnostic);
    }

    private static Descriptor ParseDescriptor(byte[] bytes)
    {
        string? ReadString(uint offset)
        {
            if (offset == 0 || offset >= bytes.Length) return null;
            var end = Array.IndexOf(bytes, (byte)0, (int)offset);
            if (end < 0) end = bytes.Length;
            var text = System.Text.Encoding.ASCII.GetString(bytes, (int)offset, end - (int)offset).Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        return new Descriptor(ReadString(BitConverter.ToUInt32(bytes, 12)), ReadString(BitConverter.ToUInt32(bytes, 16)),
            ReadString(BitConverter.ToUInt32(bytes, 20)), ReadString(BitConverter.ToUInt32(bytes, 24)),
            BitConverter.ToUInt32(bytes, 28));
    }

    private static string? DecodeAscii(ReadOnlySpan<byte> data)
    {
        var value = System.Text.Encoding.ASCII.GetString(data).Trim('\0', ' ');
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static PulseTransport ToTransport(uint bus) => bus switch
    {
        1 => PulseTransport.Scsi, 3 => PulseTransport.Ata, 4 => PulseTransport.FireWire, 7 => PulseTransport.Usb,
        8 => PulseTransport.Raid, 10 => PulseTransport.Sas, 11 => PulseTransport.Sata,
        12 => PulseTransport.Sd, 13 => PulseTransport.Mmc, 14 or 15 or 16 => PulseTransport.Virtual, 17 => PulseTransport.Nvme, _ => PulseTransport.Unknown
    };

    private static ScsiSample ReadScsiLogs(SafeFileHandle handle)
    {
        var diagnostics = new List<PulseDiagnostic>();
        var attributes = new List<PulseSmartAttribute>();
        var temperature = ReadScsiLogPage(handle, 0x0D);
        int? currentTemperature = null;
        if (temperature is not null) attributes.AddRange(ParseScsiPage(temperature, out currentTemperature));
        var exceptions = ReadScsiLogPage(handle, 0x2F);
        var health = PulseHealth.Unknown;
        string? basis = null;
        if (exceptions is not null)
        {
            attributes.AddRange(ParseScsiPage(exceptions, out _));
            var asc = ReadScsiFailurePredictionAsc(exceptions);
            if (asc == 0x5D) { health = PulseHealth.Critical; basis = "SCSI Informational Exceptions log reports failure prediction (ASC 5Dh)."; }
        }
        if (temperature is null && exceptions is null)
            diagnostics.Add(Diagnostic("scsi.logs_unavailable", "The SCSI log pages were not exposed by the controller.", "SCSI LOG SENSE"));
        return new ScsiSample(health, basis, currentTemperature, attributes, diagnostics);
    }

    private static byte[]? ReadScsiLogPage(SafeFileHandle handle, byte pageCode)
    {
        var headerLength = IntPtr.Size == 8 ? 48 : 40;
        const int dataLength = 512;
        const int senseLength = 32;
        var buffer = new byte[headerLength + dataLength + senseLength];
        BitConverter.GetBytes((ushort)headerLength).CopyTo(buffer, 0);
        buffer[6] = 10; buffer[7] = senseLength; buffer[8] = 1;
        BitConverter.GetBytes((uint)dataLength).CopyTo(buffer, 12);
        BitConverter.GetBytes(5u).CopyTo(buffer, 16);
        var dataOffsetPosition = 16;
        if (IntPtr.Size == 8) BitConverter.GetBytes((ulong)headerLength).CopyTo(buffer, dataOffsetPosition);
        else BitConverter.GetBytes((uint)headerLength).CopyTo(buffer, dataOffsetPosition);
        var senseOffset = headerLength + dataLength;
        BitConverter.GetBytes((uint)senseOffset).CopyTo(buffer, IntPtr.Size == 8 ? 24 : 20);
        var cdb = IntPtr.Size == 8 ? 28 : 24;
        buffer[cdb] = 0x4D; buffer[cdb + 2] = (byte)(0x40 | (pageCode & 0x3F));
        buffer[cdb + 7] = (byte)(dataLength >> 8); buffer[cdb + 8] = (byte)(dataLength & 0xFF);
        if (!NativeStorageIo.DeviceIoControl(handle, NativeStorageIo.IoctlScsiPassThrough, buffer,
            (uint)headerLength, buffer, (uint)buffer.Length, out var returned, IntPtr.Zero) || returned < headerLength + 4)
            return null;
        var page = buffer.AsSpan(headerLength, checked((int)returned) - headerLength).ToArray();
        if ((page[0] & 0x3F) != pageCode || page.Length < 4) return null;
        var pageLength = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(2, 2));
        if (pageLength > page.Length - 4) return null;
        Array.Resize(ref page, pageLength + 4);
        return page;
    }

    private static IReadOnlyList<PulseSmartAttribute> ParseScsiPage(byte[] page, out int? temperatureC)
    {
        temperatureC = null;
        var attributes = new List<PulseSmartAttribute>();
        for (var offset = 4; offset + 4 <= page.Length;)
        {
            var parameter = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(offset, 2));
            var length = page[offset + 3];
            if (offset + 4 + length > page.Length) break;
            var raw = Convert.ToHexString(page.AsSpan(offset + 4, length));
            if ((page[0] & 0x3F) == 0x0D && parameter == 0 && length == 1)
                temperatureC = page[offset + 4] <= 150 ? page[offset + 4] : null;
            attributes.Add(new PulseSmartAttribute("SCSI", parameter.ToString("X4"), $"SCSI log page 0x{page[0] & 0x3F:X2} parameter {parameter:X4}",
                Metric<string>.Available(raw, "SCSI LOG SENSE"), Metric<int>.Unsupported("SCSI LOG SENSE"),
                Metric<int>.Unsupported("SCSI LOG SENSE"), Metric<int>.Unsupported("SCSI LOG SENSE"),
                "SCSI parameter bytes are retained without vendor-specific decoding.", null));
            offset += 4 + length;
        }
        return attributes;
    }

    private static byte? ReadScsiFailurePredictionAsc(byte[] page)
    {
        for (var offset = 4; offset + 6 <= page.Length;)
        {
            var parameter = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(offset, 2));
            var length = page[offset + 3];
            if (offset + 4 + length > page.Length) break;
            if (parameter == 0 && length >= 2) return page[offset + 4];
            offset += 4 + length;
        }
        return null;
    }

    private static PulseHealth Worse(PulseHealth left, PulseHealth right)
    {
        static int Rank(PulseHealth value) => value switch { PulseHealth.Critical => 4, PulseHealth.Degraded => 3, PulseHealth.Unavailable => 2, PulseHealth.Healthy => 1, _ => 0 };
        return Rank(left) >= Rank(right) ? left : right;
    }

    private static string? Join(string? left, string? right) => string.IsNullOrWhiteSpace(right) ? left
        : string.IsNullOrWhiteSpace(left) ? right : left + " " + right;
    private static string? Combine(ulong? left, ulong? right) => left is null && right is null ? null : $"read:{left?.ToString() ?? "unknown"};write:{right?.ToString() ?? "unknown"}";
    private static Metric<string> MetricValue(string? value, string source) => value is null ? Metric<string>.Unavailable(source) : Metric<string>.Available(value, source);
    private static Metric<int> MetricValue(int? value, string source) => value is null ? Metric<int>.Unavailable(source) : Metric<int>.Available(value.Value, source);
    private static Metric<long> MetricValue(long? value, string source) => value is null ? Metric<long>.Unavailable(source) : Metric<long>.Available(value.Value, source);
    private static PulseDiagnostic Diagnostic(string code, string message, string source) => new(code, message, source, DateTimeOffset.UtcNow);

    private sealed record Descriptor(string? Vendor, string? Model, string? Firmware, string? Serial, uint BusType);
    private sealed record VolumeRead(string Id, string? Label, string? FileSystem, PulseVolumeKind Kind,
        IReadOnlyList<string> Mounts, long? Capacity, IReadOnlyList<int> DeviceNumbers, VolumeStorageValue? Storage,
        string? LocalMountFingerprint = null, string? MappingDiagnostic = null)
    {
        public PulseVolume Contract => new(Id, Label, FileSystem, Kind, Mounts,
            MetricValue(Capacity, "Windows volume inventory"),
            MetricValue(Storage?.FreeBytes, "GetDiskFreeSpaceEx"),
            MetricValue(Storage is { CapacityBytes: { } total, FreeBytes: { } free } ? Math.Max(0, total - free) : null, "GetDiskFreeSpaceEx"),
            [], Storage is null ? "Volume capacity is unavailable." : MappingDiagnostic, LocalMountFingerprint);
    }
    private sealed record VolumeStorageValue(long? CapacityBytes, long? FreeBytes);
    private sealed record ScsiSample(PulseHealth Health, string? HealthBasis, int? TemperatureC,
        IReadOnlyList<PulseSmartAttribute> Attributes, IReadOnlyList<PulseDiagnostic> Diagnostics);

    private delegate bool VolumeEnumerator(IntPtr handle, System.Text.StringBuilder volumeName, uint length);

    [DllImport("kernel32.dll", EntryPoint = "FindFirstVolumeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolume(System.Text.StringBuilder volumeName, uint bufferLength);
    [DllImport("kernel32.dll", EntryPoint = "FindNextVolumeW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FindNextVolume(IntPtr handle, System.Text.StringBuilder volumeName, uint bufferLength);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FindVolumeClose(IntPtr handle);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNamesForVolumeNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetVolumePathNamesForVolumeName(string volumeName, System.Text.StringBuilder paths, uint bufferLength, out uint returnLength);
    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode)] private static extern uint GetDriveType(string rootPath);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetVolumeInformation(string rootPath, System.Text.StringBuilder volumeName,
        uint volumeNameSize, out uint serialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
        System.Text.StringBuilder fileSystemName, uint fileSystemNameSize);
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetDiskFreeSpaceEx(string directoryName, out long freeBytesAvailable,
        out long totalNumberOfBytes, out long totalNumberOfFreeBytes);
}
