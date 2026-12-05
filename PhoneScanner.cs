using Windows.Devices.Enumeration;
using Windows.Devices.Portable;
using Windows.Storage;
using Windows.Foundation;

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
    internal bool FoundMediaRoot { get; set; }
    internal bool Incomplete { get; set; }
    internal string LastActivity { get; set; } = "Opening the iPhone";
}

internal static class PhoneScanner
{
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".heic", ".heif", ".png", ".gif", ".tif", ".tiff", ".dng",
        ".mov", ".mp4", ".m4v", ".avi", ".3gp"
    };

    internal static async Task<T> DeviceOperationAsync<T>(Func<IAsyncOperation<T>> startOperation, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var deviceToken = timeout.Token;
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            // A driver can block even while creating its WinRT async operation.
            var pending = Task.Run(async () =>
            {
                deviceToken.ThrowIfCancellationRequested();
                var result = await startOperation().AsTask(deviceToken);
                if (deviceToken.IsCancellationRequested)
                {
                    if (result is IDisposable disposable) disposable.Dispose();
                    deviceToken.ThrowIfCancellationRequested();
                }
                return result;
            }, deviceToken);
            return await pending.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The iPhone did not respond within 60 seconds. Keep it unlocked; reconnect it and retry.");
        }
        catch (TimeoutException)
        {
            timeout.Cancel();
            throw new TimeoutException("The iPhone did not respond within 60 seconds. Keep it unlocked; reconnect it and retry.");
        }
    }

    internal static async Task<List<PhoneDevice>> FindDevicesAsync(CancellationToken cancellationToken = default)
    {
        var devices = await DeviceOperationAsync(() => DeviceInformation.FindAllAsync(StorageDevice.GetDeviceSelector()), cancellationToken);
        return devices.Select(d => new PhoneDevice(d.Id, d.Name)).ToList();
    }

    internal static async Task<ScanResult> ScanAsync(PhoneDevice device, DateTime cutoff, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var result = new ScanResult();
        var trackedProgress = new ScanProgress(result, progress);
        await PreservePartialScanAsync(result, async () =>
        {
            trackedProgress.Report("Opening the iPhone. Waiting for Windows USB access...");
            cancellationToken.ThrowIfCancellationRequested();
            var root = await Task.Run(() => StorageDevice.FromId(device.Id), cancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(60), cancellationToken) ??
                throw new IOException("Windows could not open this device. Unlock and trust the iPhone, then try again.");
            await FindMediaRootAsync(root, "", cutoff, result, trackedProgress, 0, cancellationToken);
            if (!result.FoundMediaRoot)
            {
                result.Incomplete = true;
                result.Warnings.Add("No DCIM or Internal Storage folder was found. Unlock the iPhone, trust this PC, and check that photos are available locally.");
            }
        }, cancellationToken);
        return result;
    }

    internal static async Task PreservePartialScanAsync(ScanResult result, Func<Task> scan, CancellationToken cancellationToken)
    {
        try { await scan(); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result.Incomplete = true;
            result.Warnings.Add($"Scan stopped by user during: {result.LastActivity}. Some files and folders were not checked.");
        }
        catch (TimeoutException ex)
        {
            result.Incomplete = true;
            result.Warnings.Add($"Scan timed out during: {result.LastActivity}. {ex.Message} Some files and folders were not checked.");
        }
    }

    private sealed class ScanProgress(ScanResult result, IProgress<string> target) : IProgress<string>
    {
        public void Report(string value)
        {
            result.LastActivity = value;
            target.Report(value);
        }
    }

    private static async Task FindMediaRootAsync(StorageFolder folder, string path, DateTime cutoff, ScanResult result, IProgress<string> progress, int depth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress.Report("Looking for camera storage: " + (string.IsNullOrEmpty(path) ? "device root" : path));
        if (depth > 8)
        {
            result.Incomplete = true;
            result.Warnings.Add($"Folder nesting limit reached at {path}.");
            return;
        }
        IReadOnlyList<StorageFolder> children;
        try { children = await DeviceOperationAsync(() => folder.GetFoldersAsync(), cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (Exception ex)
        {
            result.Incomplete = true;
            result.Warnings.Add($"Cannot list {path}: {ex.Message}");
            return;
        }
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string childPath = string.IsNullOrEmpty(path) ? child.Name : path + "\\" + child.Name;
            // Some iPhones expose dated camera folders directly under Internal Storage, without DCIM.
            if (child.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase) ||
                child.Name.Equals("Internal Storage", StringComparison.OrdinalIgnoreCase))
            {
                result.FoundMediaRoot = true;
                await ScanFolderAsync(child, childPath, cutoff, result, progress, 0, cancellationToken);
            }
            else
                await FindMediaRootAsync(child, childPath, cutoff, result, progress, depth + 1, cancellationToken);
        }
    }

    private static async Task ScanFolderAsync(StorageFolder folder, string path, DateTime cutoff, ScanResult result, IProgress<string> progress, int depth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > 20)
        {
            result.Incomplete = true;
            result.Warnings.Add($"Folder nesting limit reached at {path}.");
            return;
        }
        progress.Report("Listing files in " + path);
        var updates = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            foreach (var file in await DeviceOperationAsync(() => folder.GetFilesAsync(), cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!MediaExtensions.Contains(Path.GetExtension(file.Name))) continue;
                result.MediaCount++;
                if (result.MediaCount == 1 || updates.ElapsedMilliseconds >= 150)
                {
                    progress.Report($"Reading dates: {result.MediaCount:N0} media checked, {result.Eligible.Count:N0} older, {result.UnknownDates:N0} dates missing. {file.Name}");
                    updates.Restart();
                }
                try
                {
                    // Do not substitute created/modified dates for missing capture metadata.
                    var props = await DeviceOperationAsync(() => file.Properties.RetrievePropertiesAsync(new[] { "System.Photo.DateTaken" }), cancellationToken);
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
                    try { size = (await DeviceOperationAsync(() => file.GetBasicPropertiesAsync(), cancellationToken)).Size; }
                    catch (OperationCanceledException) { throw; }
                    catch (TimeoutException) { throw; }
                    catch (Exception ex) { result.Warnings.Add($"Size unavailable for {path}\\{file.Name}: {ex.Message}"); }
                    result.Eligible.Add(new PhoneItem(file, path + "\\" + file.Name, captured, property, size));
                }
                catch (OperationCanceledException) { throw; }
                catch (TimeoutException) { throw; }
                catch (Exception ex)
                {
                    result.UnknownDates++;
                    result.Warnings.Add($"Cannot read capture date for {path}\\{file.Name}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (Exception ex) { result.Incomplete = true; result.Warnings.Add($"Cannot list files in {path}: {ex.Message}"); }

        try
        {
            foreach (var child in await DeviceOperationAsync(() => folder.GetFoldersAsync(), cancellationToken))
                await ScanFolderAsync(child, path + "\\" + child.Name, cutoff, result, progress, depth + 1, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (Exception ex) { result.Incomplete = true; result.Warnings.Add($"Cannot list subfolders in {path}: {ex.Message}"); }
    }
}
