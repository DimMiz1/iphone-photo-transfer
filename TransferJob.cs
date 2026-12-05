using System.Diagnostics;

namespace IPhonePhotoTransfer;

internal record JobStatus(string Overall, string? File, double? OverallFraction, double? FileFraction);

internal sealed class JobResult
{
    internal ScanResult? Scan { get; set; }
    internal string Root { get; init; } = "";
    internal int Copied { get; set; }
    internal int AlreadyCopied { get; set; }
    internal int Failed { get; set; }
    internal long CopiedBytes { get; set; }
    internal int LastBatch { get; set; }
    internal bool Stopped { get; set; }
    internal string? Problem { get; set; }
    internal int Photos { get; set; }
    internal int Videos { get; set; }

    /// <summary>True only when every file taken before the cutoff that the iPhone showed is verified on this PC.</summary>
    internal bool Complete => Scan is { Incomplete: false } && Problem == null && !Stopped && Failed == 0;
}

internal static class TransferJob
{
    internal const string FolderName = "iPhone transfer";
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mov", ".mp4", ".m4v", ".avi", ".3gp" };

    internal delegate ScanResult Scanner(IProgress<ScanProgress> progress, CancellationToken token);

    internal static async Task<JobResult> RunAsync(Scanner scan, DateTime cutoff, string destination,
        IProgress<JobStatus> status, IProgress<string> log, CancellationToken token, long batchLimit = BatchLayout.UsbBatchLimit)
    {
        var result = new JobResult { Root = Path.Combine(destination, FolderName) };
        try
        {
            status.Report(new JobStatus("Checking the iPhone (this takes about 1-2 minutes)...", null, null, null));
            var scanStatus = new Relay<ScanProgress>(p => status.Report(new JobStatus(
                p.FolderTotal == 0
                    ? p.Activity
                    : $"Checking iPhone folder {Math.Min(p.FoldersDone + 1, p.FolderTotal)} of {p.FolderTotal} - found {p.Eligible:N0} files to copy ({p.EligibleBytes / 1e9:F2} GB)",
                p.FolderTotal == 0 ? null : p.Activity, p.FolderTotal == 0 ? null : (double)p.FoldersDone / p.FolderTotal, null)));
            var scanned = await Task.Run(() => scan(scanStatus, token), token).WaitAsync(token);
            result.Scan = scanned;
            foreach (var item in scanned.Eligible)
            {
                if (Path.GetExtension(item.Name).Equals(".aae", StringComparison.OrdinalIgnoreCase)) continue;
                if (VideoExtensions.Contains(Path.GetExtension(item.Name))) result.Videos++; else result.Photos++;
            }
            log.Report($"The iPhone shows {scanned.Files:N0} files. {scanned.Eligible.Count:N0} were taken before {cutoff:yyyy-MM-dd} " +
                $"({scanned.EligibleBytes / 1e9:F2} GB: {result.Photos:N0} photos, {result.Videos:N0} videos). {scanned.Newer:N0} newer files stay on the iPhone.");
            foreach (string warning in scanned.Warnings) log.Report("WARNING: " + warning);
            if (scanned.Incomplete)
                log.Report("WARNING: Some iPhone folders could not be read. Do NOT delete anything from the iPhone until a run finishes without warnings.");

            var record = TransferRecord.Open(result.Root, batchLimit);
            var todo = scanned.Eligible.Where(i => !record.Contains(i)).OrderBy(i => i.Captured).ToList();
            result.AlreadyCopied = scanned.Eligible.Count - todo.Count;
            if (result.AlreadyCopied > 0)
                log.Report($"{result.AlreadyCopied:N0} files were already copied and verified earlier; skipping them.");
            WriteUsbInstructions(result.Root);

            long totalBytes = todo.Sum(i => i.Size);
            string? spaceProblem = CheckFreeSpace(result.Root, totalBytes);
            if (spaceProblem != null)
            {
                result.Problem = spaceProblem;
                log.Report("STOPPED: " + spaceProblem);
                return result;
            }

            long doneBytes = 0;
            int consecutiveFailures = 0;
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < todo.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = todo[i];
                long before = doneBytes;
                string Overall(long current)
                {
                    long processed = before + current;
                    double seconds = clock.Elapsed.TotalSeconds;
                    double speed = seconds > 3 ? (result.CopiedBytes + current) / seconds : 0;
                    string eta = speed > 0 ? $" - {Remaining((totalBytes - processed) / speed)} left" : "";
                    string rate = speed > 0 ? $" - {speed / 1e6:F0} MB/s" : "";
                    return $"Copying file {i + 1:N0} of {todo.Count:N0} - {processed / 1e9:F2} of {totalBytes / 1e9:F2} GB{rate}{eta}";
                }
                var fileStatus = new Relay<CopyProgress>(p =>
                {
                    long current = p.Phase == "Copying" ? p.Bytes : item.Size;
                    status.Report(new JobStatus(Overall(current),
                        $"{item.Name} (taken {item.Captured:yyyy-MM-dd}): {p.Phase.ToLowerInvariant()} {p.Bytes / 1e6:F1} of {(p.Total ?? item.Size) / 1e6:F1} MB",
                        totalBytes > 0 ? (double)(before + current) / totalBytes : null,
                        p.Total is > 0 ? (double)p.Bytes / p.Total.Value : null));
                });
                status.Report(new JobStatus(Overall(0), $"Opening {item.Name} on the iPhone...", totalBytes > 0 ? (double)before / totalBytes : null, null));
                try
                {
                    var opened = await Task.Run(item.OpenRead, token).WaitAsync(TimeSpan.FromSeconds(60), token);
                    SavedCopy saved;
                    await using (opened)
                        saved = await TransferEngine.CopyToBatchAsync(opened, result.Root, item.Name, item.Captured,
                            item.Size > 0 ? item.Size : null, record.Batches, token, fileStatus);
                    await record.AddVerifiedAsync(item, saved);
                    result.Copied++;
                    result.CopiedBytes += saved.Bytes;
                    consecutiveFailures = 0;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    result.Failed++;
                    consecutiveFailures++;
                    string reason = ex is TimeoutException ? "The iPhone did not respond within 60 seconds." : ex.Message;
                    log.Report($"FAILED {item.DevicePath}: {reason}");
                    await record.AddFailedAsync(item, reason);
                    if (consecutiveFailures >= 3)
                    {
                        result.Problem = "The iPhone stopped responding (3 files in a row failed). Unlock it, check the cable, then click Start again. " +
                            "Finished copies are kept and will be skipped.";
                        log.Report("STOPPED: " + result.Problem);
                        break;
                    }
                }
                doneBytes += item.Size;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result.Stopped = true;
            log.Report("Stopped. Finished copies are kept; click Start again to continue where it stopped.");
        }
        finally
        {
            if (Directory.Exists(result.Root))
                result.LastBatch = Directory.EnumerateDirectories(result.Root, "Batch-*").Count();
        }
        if (result.Scan != null && Directory.Exists(result.Root))
        {
            try { await File.WriteAllTextAsync(Path.Combine(result.Root, "HOW-TO-FREE-IPHONE-SPACE.txt"), Guide.FreeUpSpace(cutoff, result)); }
            catch (IOException) { }
        }
        return result;
    }

    private static string Remaining(double seconds) =>
        seconds >= 3600 ? $"about {seconds / 3600:F1} h" : seconds >= 90 ? $"about {Math.Ceiling(seconds / 60)} min" : "less than 2 min";

    private static string? CheckFreeSpace(string root, long neededBytes)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
            long spare = 1_000_000_000;
            if (drive.AvailableFreeSpace < neededBytes + spare)
                return $"Not enough free space on {drive.Name}: {neededBytes / 1e9:F1} GB needed plus 1 GB spare, but only " +
                    $"{drive.AvailableFreeSpace / 1e9:F1} GB is free. Choose a folder on another drive or free up space.";
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static void WriteUsbInstructions(string root)
    {
        File.WriteAllText(Path.Combine(root, "USB-STICK-INSTRUCTIONS.txt"),
            "Each Batch-NNN folder holds at most 15 GB, so it fits on a 16 GB USB stick.\r\n" +
            "1. Copy ONE whole Batch folder to the empty USB stick.\r\n" +
            "2. On your main PC, copy that Batch folder from the stick to your photos folder.\r\n" +
            "3. Empty the stick and repeat with the next Batch folder.\r\n\r\n" +
            "Format the stick as exFAT (not FAT32) if any video is larger than 4 GB.\r\n" +
            "Keep this folder on the first PC until every batch is safely on the main PC.\r\n" +
            "manifest.csv lists every file with its SHA-256 checksum. Nothing on the iPhone was deleted by this app.\r\n");
    }

    private sealed class Relay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

internal static class Guide
{
    internal static string FreeUpSpace(DateTime cutoff, JobResult? result)
    {
        string status = result == null
            ? "Run a transfer first. Only delete after the app says ALL files were copied and verified."
            : result.Complete
                ? $"Copy finished: all {result.Scan!.Eligible.Count:N0} files taken before {cutoff:yyyy-MM-dd} are verified in:\r\n{result.Root}\r\n" +
                  $"That is about {result.Photos:N0} photos and {result.Videos:N0} videos (a Live Photo counts as 1 on the iPhone but has 2 files here)."
                : "NOT READY: the last run did not finish cleanly (stopped, failed files, or unreadable folders). Click Start again until it says everything is copied. Do NOT delete yet.";
        return
            "FREE UP SPACE ON YOUR IPHONE\r\n" +
            "============================\r\n" +
            status + "\r\n\r\n" +
            "Why this is not automatic: your iPhone reports every file as \"not deletable\" over USB, so no Windows app can delete them.\r\n" +
            "Apple only allows deleting photos on the iPhone itself (or on iCloud.com).\r\n\r\n" +
            "BEFORE deleting: open a few photos and videos from the copied folders, and ideally finish moving the batches to your main PC.\r\n\r\n" +
            "OPTION A - on the iPhone:\r\n" +
            "  1. Open Photos and go to the full library grid (all photos, oldest at the top).\r\n" +
            $"  2. Scroll to the LAST photo taken before {cutoff:d MMMM yyyy}. Tap Select.\r\n" +
            "  3. Touch that photo and, without lifting your finger, slide left and then UP to the top of the screen.\r\n" +
            "     Keep holding at the top edge: it scrolls and selects everything older automatically, back to the first photo.\r\n" +
            "  4. Check the count at the top, tap the Trash icon, then Delete.\r\n" +
            "  5. Open Recently Deleted (in Albums/Utilities), tap Select, then Delete All. Space is freed only after this step.\r\n\r\n" +
            "OPTION B - faster with iCloud Photos ON: on a computer, sign in at icloud.com/photos, click the oldest photo,\r\n" +
            $"  scroll to the last photo taken before {cutoff:d MMMM yyyy}, Shift+click it, click Delete, then empty Recently Deleted.\r\n\r\n" +
            "WARNING: if iCloud Photos is ON, deleting also removes the photos from iCloud and ALL your devices.\r\n" +
            "Your copies from this app will then be the only ones, so keep them on two drives (this PC and your main PC).\r\n";
    }
}
