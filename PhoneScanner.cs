using Windows.Devices.Enumeration;
using Windows.Devices.Portable;
using Windows.Storage;

namespace IPhonePhotoTransfer;

internal record PhoneDevice(string Id, string Name)
{
    public override string ToString() => Name;
}

internal record PhoneItem(StorageFile File, string RelativePath, DateTimeOffset Captured, string DateProperty, ulong? Size);

internal sealed class ScanResult
{
    internal List<PhoneItem> Eligible { get; } = new();
    internal List<string> Warnings { get; } = new();
    internal int UnknownDates { get; set; }
    internal int Newer { get; set; }
    internal int MediaCount { get; set; }
    internal bool FoundDcim { get; set; }
}

internal static class PhoneScanner
{
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".heic", ".heif", ".png", ".gif", ".tif", ".tiff", ".dng",
        ".mov", ".mp4", ".m4v", ".avi", ".3gp"
    };

    internal static async Task<List<PhoneDevice>> FindDevicesAsync()
    {
        var devices = await DeviceInformation.FindAllAsync(StorageDevice.GetDeviceSelector());
        return devices.Select(d => new PhoneDevice(d.Id, d.Name)).ToList();
    }

    internal static async Task<ScanResult> ScanAsync(PhoneDevice device, DateTime cutoff, Action<string> progress)
    {
        var result = new ScanResult();
        var root = StorageDevice.FromId(device.Id) ?? throw new IOException("Windows could not open this device. Unlock and trust the iPhone, then try again.");
        await FindDcimAsync(root, "", cutoff, result, progress, 0);
        if (!result.FoundDcim)
            result.Warnings.Add("No DCIM folder was found. Unlock the iPhone, trust this PC, and check that photos are available locally.");
        return result;
    }

    private static async Task FindDcimAsync(StorageFolder folder, string path, DateTime cutoff, ScanResult result, Action<string> progress, int depth)
    {
        if (depth > 8)
        {
            result.Warnings.Add($"Folder nesting limit reached at {path}.");
            return;
        }
        IReadOnlyList<StorageFolder> children;
        try { children = await folder.GetFoldersAsync(); }
        catch (Exception ex)
        {
            result.Warnings.Add($"Cannot list {path}: {ex.Message}");
            return;
        }
        foreach (var child in children)
        {
            string childPath = string.IsNullOrEmpty(path) ? child.Name : path + "\\" + child.Name;
            if (child.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase))
            {
                result.FoundDcim = true;
                await ScanFolderAsync(child, childPath, cutoff, result, progress, 0);
            }
            else
                await FindDcimAsync(child, childPath, cutoff, result, progress, depth + 1);
        }
    }

    private static async Task ScanFolderAsync(StorageFolder folder, string path, DateTime cutoff, ScanResult result, Action<string> progress, int depth)
    {
        if (depth > 20)
        {
            result.Warnings.Add($"Folder nesting limit reached at {path}.");
            return;
        }
        progress("Scanning " + path);
        try
        {
            foreach (var file in await folder.GetFilesAsync())
            {
                if (!MediaExtensions.Contains(Path.GetExtension(file.Name))) continue;
                result.MediaCount++;
                try
                {
                    // Do not substitute created/modified dates for missing capture metadata.
                    var props = await file.Properties.RetrievePropertiesAsync(new[] { "System.Photo.DateTaken" });
                    DateTimeOffset captured = DateTimeOffset.MinValue;
                    string property = "";
                    foreach (string key in new[] { "System.Photo.DateTaken" })
                    {
                        if (props.TryGetValue(key, out var value) && value is DateTimeOffset date && date.Year > 1601)
                        {
                            captured = date;
                            property = key;
                            break;
                        }
                    }
                    if (captured == DateTimeOffset.MinValue) { result.UnknownDates++; continue; }
                    if (!TransferEngine.IsOlder(captured, cutoff)) { result.Newer++; continue; }
                    ulong? size = null;
                    try { size = (await file.GetBasicPropertiesAsync()).Size; }
                    catch (Exception ex) { result.Warnings.Add($"Size unavailable for {path}\\{file.Name}: {ex.Message}"); }
                    result.Eligible.Add(new PhoneItem(file, path + "\\" + file.Name, captured, property, size));
                }
                catch (Exception ex)
                {
                    result.UnknownDates++;
                    result.Warnings.Add($"Cannot read capture date for {path}\\{file.Name}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) { result.Warnings.Add($"Cannot list files in {path}: {ex.Message}"); }

        try
        {
            foreach (var child in await folder.GetFoldersAsync())
                await ScanFolderAsync(child, path + "\\" + child.Name, cutoff, result, progress, depth + 1);
        }
        catch (Exception ex) { result.Warnings.Add($"Cannot list subfolders in {path}: {ex.Message}"); }
    }
}
