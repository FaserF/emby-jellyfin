using Jellyfin.Plugin.Emby.Configuration;

namespace Jellyfin.Plugin.Emby.Services;

public sealed record EmbyMountEntry(string Device, string MountPoint, string FileSystemType, bool IsReadOnly);

public sealed class EmbyStorageResolutionResult
{
    public string TargetPath { get; init; } = string.Empty;
    public string PhysicalStoragePath { get; init; } = string.Empty;
    public bool UseSymlink { get; init; }
    public string DetectionMode { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
}

public class EmbyStoragePathResolver
{
    private static readonly HashSet<string> RemoteFsTypes = new(StringComparer.OrdinalIgnoreCase)
        { "nfs", "nfs4", "cifs", "smb", "smb3", "smbfs", "davfs", "davfs2", "glusterfs", "ceph", "9p", "lustre", "afs", "ncpfs", "fuse.rclone", "fuse.mergerfs" };

    private readonly Func<IReadOnlyList<EmbyMountEntry>> _getMounts;

    public EmbyStoragePathResolver(Func<IReadOnlyList<EmbyMountEntry>>? getMounts = null)
    {
        _getMounts = getMounts ?? ReadProcMounts;
    }

    public EmbyStorageResolutionResult Resolve(PluginConfiguration config, string libraryRoot)
    {
        var normalizedTarget = string.IsNullOrWhiteSpace(libraryRoot) ? "/data/emby" : libraryRoot.Trim().TrimEnd('/', '\\');

        if (!string.IsNullOrWhiteSpace(config.DedicatedStoragePath))
        {
            var physical = config.DedicatedStoragePath.Trim().TrimEnd('/', '\\');
            var useSymlink = config.EnableSymlink && !string.Equals(normalizedTarget, physical, StringComparison.OrdinalIgnoreCase);
            return new EmbyStorageResolutionResult
            {
                TargetPath = normalizedTarget,
                PhysicalStoragePath = physical,
                UseSymlink = useSymlink,
                DetectionMode = "Manual",
                Reason = useSymlink ? $"Using DedicatedStoragePath '{physical}' with symlink." : $"Writing directly to '{physical}'."
            };
        }

        if (!config.EnableSymlink)
        {
            return new EmbyStorageResolutionResult
            {
                TargetPath = normalizedTarget,
                PhysicalStoragePath = normalizedTarget,
                UseSymlink = false,
                DetectionMode = "Direct",
                Reason = "Symlink offloading is disabled."
            };
        }

        var mounts = _getMounts();
        var mount = FindLongestMount(normalizedTarget, mounts);
        if (mount != null && RemoteFsTypes.Contains(mount.FileSystemType))
        {
            var localFallback = "/tmp/emby-federation-cache";
            return new EmbyStorageResolutionResult
            {
                TargetPath = normalizedTarget,
                PhysicalStoragePath = localFallback,
                UseSymlink = true,
                DetectionMode = "Auto (Remote/Union Mount)",
                Reason = $"Target sits on remote/union mount ({mount.FileSystemType} at '{mount.MountPoint}'); offloading to '{localFallback}'."
            };
        }

        return new EmbyStorageResolutionResult
        {
            TargetPath = normalizedTarget,
            PhysicalStoragePath = normalizedTarget,
            UseSymlink = false,
            DetectionMode = "Direct (Local FS)",
            Reason = "Target is already on local storage."
        };
    }

    public static EmbyMountEntry? FindLongestMount(string path, IReadOnlyList<EmbyMountEntry> mounts)
    {
        return mounts
            .Where(m => path.StartsWith(m.MountPoint, StringComparison.Ordinal))
            .OrderByDescending(m => m.MountPoint.Length)
            .FirstOrDefault();
    }

    public static IReadOnlyList<EmbyMountEntry> ReadProcMounts()
    {
        var list = new List<EmbyMountEntry>();
        try
        {
            if (!File.Exists("/proc/mounts")) return list;
            foreach (var line in File.ReadAllLines("/proc/mounts"))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4)
                {
                    list.Add(new EmbyMountEntry(parts[0], parts[1], parts[2], parts[3].Split(',').Contains("ro")));
                }
            }
        }
        catch
        {
            // Ignore non-Linux hosts
        }

        return list;
    }
}
