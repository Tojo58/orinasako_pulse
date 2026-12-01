using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Core;

namespace Orinasako.Pulse.Transport;

internal static class RemoteTelemetrySanitizer
{
    public static PulseSnapshot Snapshot(PulseSnapshot snapshot, string serverUrl, MachineIdentityStore identity)
    {
        var diskIds = snapshot.Disks.ToDictionary(static disk => disk.Id,
            disk => identity.CreateRemoteDeviceId(serverUrl, "disk", disk.Id), StringComparer.Ordinal);
        var disks = snapshot.Disks.Select(disk => disk with
        {
            Id = diskIds[disk.Id],
            DeviceNumber = null,
            Transport = RemoteTransport(disk.Transport),
            StorageIdentity = null
        }).ToArray();
        var volumes = snapshot.Volumes.Select(volume => volume with
        {
            Id = identity.CreateRemoteDeviceId(serverUrl, "volume", volume.Id),
            Label = null,
            MountPoints = [],
            LocalMountFingerprint = null,
            RemoteName = null,
            PhysicalDiskIds = volume.PhysicalDiskIds
                .Where(diskIds.ContainsKey)
                .Select(diskId => diskIds[diskId])
                .Distinct(StringComparer.Ordinal)
                .ToArray()
        }).ToArray();
        return snapshot with { Disks = disks, Volumes = volumes };
    }

    // Extra local bus distinctions are not part of the existing remote v1 schema.
    private static PulseTransport RemoteTransport(PulseTransport transport) =>
        transport is PulseTransport.FireWire or PulseTransport.Sd or PulseTransport.Mmc
            ? PulseTransport.Other : transport;

    public static PulseChange Change(PulseChange change, string serverUrl, MachineIdentityStore identity) =>
        change with { DeviceId = identity.CreateRemoteDeviceId(serverUrl, "disk", change.DeviceId) };

    public static PulseDisk Disk(PulseDisk disk, string serverUrl, MachineIdentityStore identity) =>
        disk with { Id = identity.CreateRemoteDeviceId(serverUrl, "disk", disk.Id), DeviceNumber = null, Transport = RemoteTransport(disk.Transport), StorageIdentity = null };
}
