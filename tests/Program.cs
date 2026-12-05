using System.Security.Cryptography;
using System.Text;
using IPhonePhotoTransfer;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var cutoff = new DateTime(2025, 1, 1);
Check(TransferEngine.IsOlder(new DateTimeOffset(2024, 12, 30, 12, 0, 0, TimeSpan.Zero), cutoff), "Older date should qualify");
Check(!TransferEngine.IsOlder(new DateTimeOffset(2025, 1, 2, 12, 0, 0, TimeSpan.Zero), cutoff), "Newer date should not qualify");
Check(!TransferEngine.IsOlder(DateTimeOffset.MinValue, cutoff), "Missing date should not qualify");
Check(!TransferEngine.IsOlder(new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(cutoff)), cutoff), "Cutoff day is excluded");
Check(TransferEngine.SafeName("CON.jpg") == "_CON.jpg", "Windows reserved names must be safe");
Check(TransferEngine.Csv("a,b", "quote\"here") == "\"a,b\",\"quote\"\"here\"", "CSV escaping failed");

string root = Path.Combine(Path.GetTempPath(), "iphone-transfer-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    byte[] data = Encoding.UTF8.GetBytes("media content");
    string session = TransferEngine.CreateSessionDirectory(root);
    string media = Path.Combine(session, "media");
    var result = await TransferEngine.CopyVerifiedAsync(new MemoryStream(data), media, "image.jpg", (ulong)data.Length, CancellationToken.None);
    Check(File.ReadAllBytes(result.Path).SequenceEqual(data), "Copy contents differ");
    Check(result.Hash == Convert.ToHexString(SHA256.HashData(data)), "Hash differs");
    var second = await TransferEngine.CopyVerifiedAsync(new MemoryStream(data), media, "image.jpg", null, CancellationToken.None);
    Check(second.Path != result.Path && File.Exists(result.Path), "Existing destination must not be overwritten");
    try
    {
        await TransferEngine.CopyVerifiedAsync(new MemoryStream(data), media, "bad.jpg", 99, CancellationToken.None);
        throw new Exception("Size mismatch must fail");
    }
    catch (IOException) { }
    try
    {
        await TransferEngine.CopyVerifiedAsync(new MemoryStream(Array.Empty<byte>()), media, "empty.jpg", null, CancellationToken.None);
        throw new Exception("Empty source must fail");
    }
    catch (IOException) { }
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    try
    {
        await TransferEngine.CopyVerifiedAsync(new MemoryStream(data), media, "cancel.jpg", null, cancellation.Token);
        throw new Exception("Cancelled copy must fail");
    }
    catch (OperationCanceledException) { }
    Check(!Directory.EnumerateFiles(media, "*.partial").Any(), "Partial files must be cleaned up");
    Check(!File.Exists(Path.Combine(media, "bad.jpg")), "Failed copy must not appear complete");

    var progress = new CapturedProgress();
    await TransferEngine.CopyVerifiedAsync(new MemoryStream(data), media, "progress.jpg", (ulong)data.Length,
        CancellationToken.None, progress);
    Check(progress.Updates.Any(p => p.Phase == "Copying"), "Copy must report that it is running");
    Check(progress.Updates.Any(p => p.Phase == "Verifying saved copy"), "Verification must be visible");
    Check(progress.Updates.Last() == new CopyProgress("Verified", data.Length, data.Length), "Final byte progress must be complete");

    try
    {
        await TransferEngine.CopyVerifiedAsync(new MemoryStream(data), media, "too-large.jpg", null,
            CancellationToken.None, maximumBytes: data.Length - 1);
        throw new Exception("Unknown-size files above the cap must fail");
    }
    catch (IOException) { }
    Check(!File.Exists(Path.Combine(media, "too-large.jpg")), "Oversized file must not be finalized");
    Check(!Directory.EnumerateFiles(media, "*.partial").Any(), "Oversized partial must be cleaned up");

    var boundaries = new BatchLayout();
    Check(boundaries.Add(10_000_000_000) == 1, "First file should be in batch 1");
    Check(boundaries.Add(5_000_000_000) == 1, "Exact capacity should fit");
    Check(boundaries.Bytes == BatchLayout.UsbBatchLimit, "Batch cap must be measured in decimal bytes");
    Check(boundaries.Add(1) == 2, "One byte over capacity must start a new batch");
    Check(boundaries.Bytes == 1, "New batch should reset used bytes");
    try { boundaries.Add(BatchLayout.UsbBatchLimit + 1); throw new Exception("Oversized files must not be assigned"); }
    catch (IOException) { }
    Check(boundaries.Number == 2 && boundaries.Bytes == 1, "Rejected file must not change the batch state");

    var smallBatches = new BatchLayout(data.Length * 2);
    string batchSession = TransferEngine.CreateSessionDirectory(root);
    var firstBatchCopy = await TransferEngine.CopyToBatchAsync(new MemoryStream(data), batchSession,
        "same.jpg", null, smallBatches, CancellationToken.None);
    var secondBatchCopy = await TransferEngine.CopyToBatchAsync(new MemoryStream(data), batchSession,
        "same.jpg", null, smallBatches, CancellationToken.None);
    var thirdBatchCopy = await TransferEngine.CopyToBatchAsync(new MemoryStream(data), batchSession,
        "same.jpg", null, smallBatches, CancellationToken.None);
    Check(firstBatchCopy.Path.Contains("Batch-001") && secondBatchCopy.Path.Contains("Batch-001") &&
        thirdBatchCopy.Path.Contains("Batch-002"), "Verified files must be placed into numbered batches");
    Check(firstBatchCopy.Path != secondBatchCopy.Path, "Same-name media must stay distinct");
    Check(File.ReadAllBytes(thirdBatchCopy.Path).SequenceEqual(data), "Batch placement must preserve the verified bytes");
    Check(!Directory.EnumerateFiles(Path.Combine(batchSession, ".incoming")).Any(), "Staging must not retain media after placement");

    using var verifyCancellation = new CancellationTokenSource();
    try
    {
        await TransferEngine.CopyToBatchAsync(new MemoryStream(data), batchSession, "stop-during-verify.jpg", null,
            smallBatches, verifyCancellation.Token, new CallbackProgress(update =>
            {
                if (update.Phase == "Verifying saved copy") verifyCancellation.Cancel();
            }));
        throw new Exception("Stopping during verification must not finalize a file");
    }
    catch (OperationCanceledException) { }
    Check(!Directory.EnumerateFiles(batchSession, "*stop-during-verify*", SearchOption.AllDirectories).Any(),
        "Cancelled verification must not publish media");
    Check(!Directory.EnumerateFiles(Path.Combine(batchSession, ".incoming")).Any(),
        "Cancelled verification must clean up staging");
    Console.WriteLine("Transfer safety checks passed.");
}
finally { Directory.Delete(root, true); }

using (var blockedCancellation = new CancellationTokenSource())
{
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = PhoneScanner.DeviceOperationAsync<int>(() =>
    {
        started.SetResult();
        release.Task.GetAwaiter().GetResult();
        throw new OperationCanceledException();
    }, blockedCancellation.Token);
    try
    {
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        blockedCancellation.Cancel();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("Blocked device calls must respect Stop");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("Blocked-driver cancellation check passed.");
    }
    finally { release.TrySetResult(); }
}

var timedOutScan = new ScanResult { MediaCount = 12, LastActivity = "Listing files in Internal Storage\\202603_a" };
await PhoneScanner.PreservePartialScanAsync(timedOutScan,
    () => Task.FromException(new TimeoutException("Device did not respond.")), CancellationToken.None);
Check(timedOutScan.Incomplete && timedOutScan.MediaCount == 12, "Timeout must retain scanned results and mark them incomplete");
Check(timedOutScan.Warnings.Single().Contains("202603_a") && timedOutScan.Warnings.Single().Contains("not checked"),
    "Timeout warning must identify the interrupted folder and incomplete scan");

using (var stoppedScanCancellation = new CancellationTokenSource())
{
    stoppedScanCancellation.Cancel();
    var stoppedScan = new ScanResult { MediaCount = 5, LastActivity = "Reading dates" };
    await PhoneScanner.PreservePartialScanAsync(stoppedScan,
        () => Task.FromCanceled(stoppedScanCancellation.Token), stoppedScanCancellation.Token);
    Check(stoppedScan.Incomplete && stoppedScan.MediaCount == 5 && stoppedScan.Warnings.Single().Contains("stopped by user"),
        "Stop must retain scanned results and clearly mark them incomplete");
}

try
{
    var devices = await PhoneScanner.FindDevicesAsync();
    Console.WriteLine($"Portable-device discovery succeeded; {devices.Count} device(s) found.");
    if (args.Contains("--scan-iphone"))
    {
        var iphone = devices.FirstOrDefault(d => d.Name.Contains("iPhone", StringComparison.OrdinalIgnoreCase));
        if (iphone == null)
            Console.WriteLine("No connected iPhone detected; physical scan remains untested.");
        else
        {
            int scanSeconds = args.Contains("--full-scan") ? 600 : 90;
            using var scanCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(scanSeconds));
            int updates = 0;
            try
            {
                var scanResult = await Task.Run(() => PhoneScanner.ScanAsync(iphone, DateTime.Today.AddYears(-1),
                    new CountedScanProgress(text =>
                    {
                        if (Interlocked.Increment(ref updates) <= 12) Console.WriteLine("Scan activity: " + text);
                    }), scanCancellation.Token));
                Console.WriteLine($"iPhone scan: media root found={scanResult.FoundMediaRoot}; media={scanResult.MediaCount}; eligible={scanResult.Eligible.Count}; missing dates={scanResult.UnknownDates}; warnings={scanResult.Warnings.Count}; activity updates={updates}.");
                if (args.Contains("--sample-copy"))
                {
                    var sample = scanResult.Eligible.FirstOrDefault(item => item.Size is > 0 and < 10_000_000) ??
                        throw new InvalidOperationException("No small eligible iPhone file available for sample copy");
                    string sampleFolder = Path.Combine(Path.GetTempPath(), "iphone-sample-test-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(sampleFolder);
                    try
                    {
                        var result = await Task.Run(async () =>
                        {
                            using var deviceStream = await PhoneScanner.DeviceOperationAsync(() => sample.File.OpenReadAsync(), scanCancellation.Token);
                            await using var stream = deviceStream.AsStreamForRead();
                            return await TransferEngine.CopyToBatchAsync(stream, sampleFolder, sample.File.Name,
                                sample.Size, new BatchLayout(), scanCancellation.Token);
                        });
                        Check(result.Bytes > 0 && File.Exists(result.Path), "Physical sample copy failed");
                        Console.WriteLine($"Physical iPhone sample copied and hash-verified: {result.Bytes} bytes.");
                    }
                    finally { Directory.Delete(sampleFolder, true); }
                }
            }
            catch (OperationCanceledException) when (scanCancellation.IsCancellationRequested)
            {
                Console.WriteLine($"Bounded physical scan stopped at {scanSeconds} seconds after {updates} activity updates; full library scan remains unverified.");
            }
        }
    }
}
catch (Exception ex)
{
    Console.WriteLine("Portable-device integration check failed: " + ex);
    Environment.ExitCode = 1;
}

internal sealed class CapturedProgress : IProgress<CopyProgress>
{
    internal List<CopyProgress> Updates { get; } = new();
    public void Report(CopyProgress value) => Updates.Add(value);
}

internal sealed class CountedScanProgress(Action<string> update) : IProgress<string>
{
    public void Report(string value) => update(value);
}

internal sealed class CallbackProgress(Action<CopyProgress> update) : IProgress<CopyProgress>
{
    public void Report(CopyProgress value) => update(value);
}
