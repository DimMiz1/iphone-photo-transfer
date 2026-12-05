using System.Security.Cryptography;
using System.Text;
using IPhonePhotoTransfer;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var cutoff = new DateTime(2025, 1, 1);
Check(TransferEngine.IsOlder(new DateTime(2024, 12, 31, 23, 59, 0), cutoff), "Older date should qualify");
Check(!TransferEngine.IsOlder(new DateTime(2025, 1, 1, 0, 0, 1), cutoff), "Cutoff day is excluded");
Check(TransferEngine.SafeName("CON.jpg") == "_CON.jpg", "Windows reserved names must be safe");
Check(TransferEngine.Csv("a,b", "quote\"here") == "\"a,b\",\"quote\"\"here\"", "CSV escaping failed");
Check(TransferEngine.ParseCsv(TransferEngine.Csv("a,b", "quote\"here", "")).SequenceEqual(new[] { "a,b", "quote\"here", "" }),
    "CSV parsing must reverse CSV writing");

string root = Path.Combine(Path.GetTempPath(), "iphone-transfer-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    byte[] data = Encoding.UTF8.GetBytes("media content");
    string media = Path.Combine(root, "media");
    var result = await TransferEngine.CopyVerifiedAsync(new MemoryStream(data), media, "image.jpg", data.Length, CancellationToken.None);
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
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        try
        {
            await TransferEngine.CopyVerifiedAsync(new MemoryStream(data), media, "cancel.jpg", null, cancelled.Token);
            throw new Exception("Cancelled copy must fail");
        }
        catch (OperationCanceledException) { }
    }
    Check(!Directory.EnumerateFiles(media, "*.partial").Any(), "Partial files must be cleaned up");
    Check(!File.Exists(Path.Combine(media, "bad.jpg")), "Failed copy must not appear complete");

    var progress = new Collect<CopyProgress>();
    await TransferEngine.CopyVerifiedAsync(new MemoryStream(data), media, "progress.jpg", data.Length, CancellationToken.None, progress);
    Check(progress.Items.Any(p => p.Phase == "Copying") && progress.Items.Any(p => p.Phase == "Verifying"), "Copy and verification must be visible");
    Check(progress.Items.Last() == new CopyProgress("Verified", data.Length, data.Length), "Final byte progress must be complete");

    var boundaries = new BatchLayout();
    Check(boundaries.Add(10_000_000_000) == 1 && boundaries.Add(5_000_000_000) == 1, "Exact capacity should fit in batch 1");
    Check(boundaries.Add(1) == 2 && boundaries.Bytes == 1, "One byte over capacity must start a new batch");
    try { boundaries.Add(BatchLayout.UsbBatchLimit + 1); throw new Exception("Oversized files must not be assigned"); }
    catch (IOException) { }

    var placed = await TransferEngine.CopyToBatchAsync(new MemoryStream(data), Path.Combine(root, "placed"), "IMG_1.HEIC",
        new DateTime(2023, 4, 5, 6, 7, 8), data.Length, new BatchLayout(), CancellationToken.None);
    Check(placed.Path.EndsWith(@"Batch-001\2023-04\IMG_1.HEIC"), "Files must be placed in Batch-NNN\\yyyy-MM: " + placed.Path);
    Check(File.GetLastWriteTime(placed.Path) == new DateTime(2023, 4, 5, 6, 7, 8), "Saved file must carry the date taken");

    using (var verifyCancellation = new CancellationTokenSource())
    {
        try
        {
            await TransferEngine.CopyToBatchAsync(new MemoryStream(data), Path.Combine(root, "placed"), "stop.jpg", DateTime.Today,
                null, new BatchLayout(), verifyCancellation.Token,
                new Callback<CopyProgress>(p => { if (p.Phase == "Verifying") verifyCancellation.Cancel(); }));
            throw new Exception("Stopping during verification must not finalize a file");
        }
        catch (OperationCanceledException) { }
        Check(!Directory.EnumerateFiles(Path.Combine(root, "placed"), "*stop*", SearchOption.AllDirectories).Any(), "Cancelled copy must not be published");
    }

    // Full pipeline with a fake iPhone: copy, resume without duplicates, continue the last batch, and handle failures.
    string destination = Path.Combine(root, "job");
    Directory.CreateDirectory(destination);
    PhoneItem Item(string name, DateTime date, int size, Func<Stream>? open = null)
    {
        byte[] bytes = Enumerable.Range(0, size).Select(i => (byte)(name.Length + i)).ToArray();
        return new PhoneItem(@"\Internal Storage\" + date.ToString("yyyyMM") + @"_a\" + name, name, date, size,
            open ?? (() => new MemoryStream(bytes)));
    }
    var items = new List<PhoneItem>
    {
        Item("NEW.JPG", new DateTime(2024, 3, 1), 10),
        Item("OLD.HEIC", new DateTime(2022, 1, 2), 10),
        Item("MID.MOV", new DateTime(2023, 6, 1), 10),
    };
    TransferJob.Scanner Fake(IEnumerable<PhoneItem> eligible, bool incomplete = false) => (p, t) =>
    {
        var scan = new ScanResult { Files = 5, Newer = 2, Incomplete = incomplete };
        scan.Eligible.AddRange(eligible);
        p.Report(new ScanProgress("Checking fake", 0, 1, 0, 0));
        return scan;
    };
    var statuses = new Collect<JobStatus>();
    var logs = new Collect<string>();
    var first = await TransferJob.RunAsync(Fake(items), cutoff, destination, statuses, logs, CancellationToken.None, batchLimit: 25);
    string transferRoot = Path.Combine(destination, TransferJob.FolderName);
    Check(first.Complete && first.Copied == 3 && first.Failed == 0, "Fake job must copy everything");
    Check(File.Exists(Path.Combine(transferRoot, @"Batch-001\2022-01\OLD.HEIC")) && File.Exists(Path.Combine(transferRoot, @"Batch-001\2023-06\MID.MOV")) &&
        File.Exists(Path.Combine(transferRoot, @"Batch-002\2024-03\NEW.JPG")), "Oldest files must fill Batch-001 first");
    Check(statuses.Items.Any(s => s.Overall.StartsWith("Copying file 3 of 3")) && statuses.Items.Any(s => s.Overall.StartsWith("Checking iPhone folder")),
        "Scan and copy progress must be reported");
    Check(File.Exists(Path.Combine(transferRoot, "manifest.csv")) && File.Exists(Path.Combine(transferRoot, @"Batch-002\manifest.csv")) &&
        File.Exists(Path.Combine(transferRoot, "USB-STICK-INSTRUCTIONS.txt")), "Manifests and instructions must be written");
    Check(File.ReadAllText(Path.Combine(transferRoot, "HOW-TO-FREE-IPHONE-SPACE.txt")).Contains("Copy finished"), "Guide must say the copy finished");

    File.WriteAllText(Path.Combine(transferRoot, @".incoming\leftover.partial"), "x");
    items.Add(Item("LATER.PNG", new DateTime(2024, 6, 1), 10));
    var resumed = await TransferJob.RunAsync(Fake(items), cutoff, destination, statuses, logs, CancellationToken.None, batchLimit: 25);
    Check(resumed.Complete && resumed.AlreadyCopied == 3 && resumed.Copied == 1, "Resume must skip verified files");
    Check(File.Exists(Path.Combine(transferRoot, @"Batch-002\2024-06\LATER.PNG")), "Resume must continue filling the last batch");
    Check(Directory.EnumerateFiles(transferRoot, "*", SearchOption.AllDirectories).Count(f => Path.GetExtension(f) is ".HEIC" or ".MOV" or ".JPG" or ".PNG") == 4,
        "Resume must not duplicate files");
    Check(!Directory.EnumerateFiles(Path.Combine(transferRoot, ".incoming")).Any(), "Leftover staging files must be removed");

    var broken = new List<PhoneItem>(items) { Item("BROKEN.JPG", new DateTime(2024, 7, 1), 10, () => throw new IOException("device gone")) };
    var failed = await TransferJob.RunAsync(Fake(broken), cutoff, destination, statuses, logs, CancellationToken.None, batchLimit: 25);
    Check(!failed.Complete && failed.Failed == 1 && failed.AlreadyCopied == 4, "A failed file must be reported and block 'complete'");
    Check(File.ReadAllText(Path.Combine(transferRoot, "HOW-TO-FREE-IPHONE-SPACE.txt")).Contains("NOT READY"), "Guide must warn when not finished");
    Check(File.ReadAllText(Path.Combine(transferRoot, "manifest.csv")).Contains("\"FAILED\""), "Failures must be in the manifest");

    var dead = Enumerable.Range(1, 5).Select(i => Item($"DEAD{i}.JPG", new DateTime(2024, 8, i), 10, () => throw new IOException("no reply"))).ToList();
    var stoppedEarly = await TransferJob.RunAsync(Fake(dead), cutoff, destination, statuses, logs, CancellationToken.None, batchLimit: 25);
    Check(stoppedEarly.Failed == 3 && stoppedEarly.Problem != null, "Three failures in a row must stop the run");

    var partial = await TransferJob.RunAsync(Fake(items, incomplete: true), cutoff, destination, statuses, logs, CancellationToken.None, batchLimit: 25);
    Check(!partial.Complete, "An incomplete iPhone scan must never be reported as complete");

    using (var stop = new CancellationTokenSource())
    {
        var slow = new List<PhoneItem> { Item("STOP.JPG", new DateTime(2021, 1, 1), 10, () => { stop.Cancel(); return new MemoryStream(new byte[10]); }) };
        var stopped = await TransferJob.RunAsync(Fake(slow), cutoff, destination, statuses, logs, stop.Token, batchLimit: 25);
        Check(stopped.Stopped && !stopped.Complete, "Stop must be reported");
    }

    string tight = Path.Combine(root, "space");
    Directory.CreateDirectory(tight);
    var huge = new List<PhoneItem> { new(@"\x\HUGE.MOV", "HUGE.MOV", new DateTime(2020, 1, 1), long.MaxValue / 4, () => new MemoryStream()) };
    var noSpace = await TransferJob.RunAsync(Fake(huge), cutoff, tight, statuses, logs, CancellationToken.None);
    Check(noSpace.Problem?.Contains("Not enough free space") == true && noSpace.Copied == 0, "Missing disk space must stop before copying");
    Console.WriteLine("Transfer safety and resume checks passed.");
}
finally { Directory.Delete(root, true); }

try
{
    var devices = PhoneSession.FindDevices();
    Console.WriteLine($"Portable-device discovery succeeded; {devices.Count} device(s) found: {string.Join(", ", devices)}");
    if (args.Contains("--iphone"))
    {
        // Real iPhone: copy only the oldest month into a temporary folder, run twice to prove resume, then delete the copies.
        var phone = devices.FirstOrDefault(d => d.Name.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) ??
            throw new Exception("No iPhone connected");
        var phoneCutoff = new DateTime(2022, 2, 1);
        string folder = Path.Combine(Path.GetTempPath(), "iphone-real-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            for (int run = 1; run <= 2; run++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                using var session = PhoneSession.Open(phone);
                int updates = 0;
                var job = await TransferJob.RunAsync((p, t) => session.Scan(phoneCutoff, p, t), phoneCutoff, folder,
                    new Callback<JobStatus>(_ => Interlocked.Increment(ref updates)), new Callback<string>(l => Console.WriteLine("  log: " + l)),
                    CancellationToken.None);
                Console.WriteLine($"Run {run}: {clock.Elapsed.TotalSeconds:F0}s, files on iPhone={job.Scan?.Files}, folders={job.Scan?.Folders}, " +
                    $"eligible={job.Scan?.Eligible.Count}, copied={job.Copied}, already={job.AlreadyCopied}, failed={job.Failed}, " +
                    $"deletable={job.Scan?.Deletable}, complete={job.Complete}, status updates={updates}");
                int eligible = job.Scan?.Eligible.Count ?? 0;
                Check(job.Complete && eligible > 0, "Real iPhone run must complete");
                Check(run == 1 ? job.Copied == eligible : job.Copied == 0 && job.AlreadyCopied == eligible, "Second run must skip everything");
            }
            foreach (var file in Directory.EnumerateFiles(Path.Combine(folder, TransferJob.FolderName, "Batch-001"), "*", SearchOption.AllDirectories))
                Console.WriteLine($"  saved {Path.GetRelativePath(folder, file)} {new FileInfo(file).Length:N0} bytes, date {File.GetLastWriteTime(file):yyyy-MM-dd HH:mm}");
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine("Real iPhone copy and resume check passed.");

        // Copy a median-size file of each type to prove the reported sizes match the data for every format.
        using (var session = PhoneSession.Open(phone))
        {
            var all = session.Scan(DateTime.Today.AddDays(1), null, CancellationToken.None);
            string samples = Path.Combine(Path.GetTempPath(), "iphone-type-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var group in all.Eligible.GroupBy(i => Path.GetExtension(i.Name).ToUpperInvariant()).OrderBy(g => g.Key))
                {
                    var item = group.OrderBy(i => i.Size).ElementAt(group.Count() / 2);
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    await using var stream = item.OpenRead();
                    var copy = await TransferEngine.CopyToBatchAsync(stream, samples, item.Name, item.Captured, item.Size, new BatchLayout(), CancellationToken.None);
                    Console.WriteLine($"  {group.Key}: {group.Count()} files, sample {item.Name} {copy.Bytes:N0} bytes verified in {clock.ElapsedMilliseconds} ms");
                }
            }
            finally { if (Directory.Exists(samples)) Directory.Delete(samples, true); }
        }
        Console.WriteLine("Every file type copied with matching size and SHA-256.");
    }
}
catch (Exception ex)
{
    Console.WriteLine("Portable-device check failed: " + ex);
    Environment.ExitCode = 1;
}

internal sealed class Collect<T> : IProgress<T>
{
    internal List<T> Items { get; } = new();
    public void Report(T value) { lock (Items) Items.Add(value); }
}

internal sealed class Callback<T>(Action<T> update) : IProgress<T>
{
    public void Report(T value) => update(value);
}
