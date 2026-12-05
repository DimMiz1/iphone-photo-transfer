using MediaDevices;

namespace IPhonePhotoTransfer;

internal record PhoneDevice(string Id, string Name)
{
    public override string ToString() => Name;
}

// Captured is the date the iPhone reports for the item; Photos uses the same date to order its library.
internal record PhoneItem(string DevicePath, string Name, DateTime Captured, long Size, Func<Stream> OpenRead)
{
    internal string Key => TransferRecord.Key(Captured, Size, Name);
}

internal record ScanProgress(string Activity, int FoldersDone, int FolderTotal, int Eligible, long EligibleBytes);

internal sealed class ScanResult
{
    internal List<PhoneItem> Eligible { get; } = new();
    internal List<string> Warnings { get; } = new();
    internal int Files { get; set; }
    internal int Newer { get; set; }
    internal int MissingDate { get; set; }
    internal int Folders { get; set; }
    internal int Deletable { get; set; }
    internal bool Incomplete { get; set; }
    internal long EligibleBytes => Eligible.Sum(i => i.Size);
}

/// <summary>Reads the iPhone through Windows Portable Devices (the layer File Explorer uses).</summary>
internal sealed class PhoneSession : IDisposable
{
    private readonly MediaDevice device;

    private PhoneSession(MediaDevice device) => this.device = device;

    internal static List<PhoneDevice> FindDevices() =>
        (MediaDeviceManager.Instance.GetDevices() ?? Enumerable.Empty<MediaDevice>())
            .Select(d => new PhoneDevice(d.DeviceId, Describe(d)))
            .ToList();

    private static string Describe(MediaDevice d)
    {
        foreach (string? name in new[] { d.FriendlyName, d.Description, d.Model })
            if (!string.IsNullOrWhiteSpace(name)) return name;
        return "Portable device";
    }

    internal static PhoneSession Open(PhoneDevice phone)
    {
        var device = (MediaDeviceManager.Instance.GetDevices() ?? Enumerable.Empty<MediaDevice>()).FirstOrDefault(d => d.DeviceId == phone.Id) ??
            throw new IOException("The iPhone is no longer connected. Reconnect it, unlock it, tap Trust, then click Refresh.");
        device.Connect(MediaDeviceAccess.GenericRead, MediaDeviceShare.Read);
        return new PhoneSession(device);
    }

    internal ScanResult Scan(DateTime cutoff, IProgress<ScanProgress>? progress, CancellationToken token)
    {
        var result = new ScanResult();
        var folders = new List<string>();
        var pending = new Queue<(string Path, int Depth)>();
        progress?.Report(new ScanProgress("Opening iPhone storage", 0, 0, 0, 0));
        foreach (string root in device.GetDirectories(@"\")) pending.Enqueue((root, 0));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (path, depth) = pending.Dequeue();
            folders.Add(path);
            progress?.Report(new ScanProgress("Finding folders: " + path, 0, 0, 0, 0));
            if (depth >= 10)
            {
                result.Incomplete = true;
                result.Warnings.Add("Folder nesting limit reached at " + path);
                continue;
            }
            try
            {
                foreach (string child in device.GetDirectories(path)) pending.Enqueue((child, depth + 1));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Incomplete = true;
                result.Warnings.Add($"Cannot list folders in {path}: {ex.Message}");
            }
        }
        if (folders.Count == 0)
        {
            result.Incomplete = true;
            result.Warnings.Add("The iPhone shows no storage. Unlock it, tap Trust on the iPhone, then click Refresh and Start again.");
            return result;
        }

        // iPhone camera folders are named by month (for example 202203_a), so this processes the oldest first.
        folders.Sort(StringComparer.OrdinalIgnoreCase);
        result.Folders = folders.Count;
        long eligibleBytes = 0;
        for (int i = 0; i < folders.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            string folder = folders[i];
            progress?.Report(new ScanProgress("Checking " + folder, i, folders.Count, result.Eligible.Count, eligibleBytes));
            try
            {
                foreach (var entry in device.GetDirectoryInfo(folder).EnumerateFiles())
                {
                    token.ThrowIfCancellationRequested();
                    if (entry is not MediaFileInfo file) continue;
                    result.Files++;
                    if ((file.Attributes & MediaFileAttributes.CanDelete) != 0) result.Deletable++;
                    // Missing dates are skipped rather than guessed.
                    if (file.CreationTime is not DateTime captured || captured.Year < 1990)
                    {
                        result.MissingDate++;
                        continue;
                    }
                    if (!TransferEngine.IsOlder(captured, cutoff)) { result.Newer++; continue; }
                    long size = (long)Math.Min(file.Length, long.MaxValue);
                    result.Eligible.Add(new PhoneItem(file.FullName, file.Name, captured, size, file.OpenRead));
                    eligibleBytes += size;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Incomplete = true;
                result.Warnings.Add($"Cannot read folder {folder}: {ex.Message}");
            }
        }
        progress?.Report(new ScanProgress("Finished checking the iPhone", folders.Count, folders.Count, result.Eligible.Count, eligibleBytes));
        if (result.MissingDate > 0)
            result.Warnings.Add($"{result.MissingDate} file(s) have no date on the iPhone and were not copied.");
        return result;
    }

    public void Dispose()
    {
        try { if (device.IsConnected) device.Disconnect(); } catch { }
        try { device.Dispose(); } catch { }
    }
}
