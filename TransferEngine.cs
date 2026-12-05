using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;

namespace IPhonePhotoTransfer;

internal record CopyProgress(string Phase, long Bytes, long? Total);

internal sealed class BatchLayout
{
    // A nominal 16 GB stick needs space for formatting and manifest files.
    internal const long UsbBatchLimit = 15_000_000_000;
    private readonly long limit;
    internal int Number { get; private set; } = 1;
    internal long Bytes { get; private set; }

    internal BatchLayout(long limit = UsbBatchLimit)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        this.limit = limit;
    }

    internal int Add(long bytes)
    {
        if (bytes <= 0 || bytes > limit)
            throw new IOException($"File cannot fit in a batch (maximum {limit:N0} bytes).");
        if (bytes > limit - Bytes) { Number++; Bytes = 0; }
        Bytes += bytes;
        return Number;
    }
}

internal static class TransferEngine
{
    internal static bool IsOlder(DateTimeOffset captured, DateTime cutoff) =>
        captured != DateTimeOffset.MinValue &&
        captured.LocalDateTime.Date < cutoff.Date;

    internal static string Csv(params string[] values) =>
        string.Join(",", values.Select(v => "\"" + v.Replace("\"", "\"\"") + "\""));

    internal static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) || c < 32 ? '_' : c).ToArray())
            .TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(clean) || clean is "." or "..")
            return "_";
        var stem = clean.Split('.')[0];
        if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }
            .Contains(stem, StringComparer.OrdinalIgnoreCase))
            clean = "_" + clean;
        return clean;
    }

    internal static string CreateSessionDirectory(string destination)
    {
        // A random session name and a create-new marker avoid merging with an existing run.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            string dir = Path.Combine(destination, "iPhone-transfer-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
            if (Directory.Exists(dir)) continue;
            Directory.CreateDirectory(dir);
            return dir;
        }
        throw new IOException("Could not create a unique transfer folder.");
    }

    internal static async Task<(string Path, long Bytes, string Hash)> CopyVerifiedAsync(
        Stream source, string destinationDirectory, string fileName, ulong? expectedBytes,
        CancellationToken cancellationToken, IProgress<CopyProgress>? progress = null,
        long maximumBytes = long.MaxValue)
    {
        if (expectedBytes is > 0 && expectedBytes.Value > (ulong)maximumBytes)
            throw new IOException($"This file exceeds the {maximumBytes:N0}-byte batch limit. It was not copied.");
        Directory.CreateDirectory(destinationDirectory);
        string finalName = SafeName(fileName);
        string tempPath = Path.Combine(destinationDirectory, ".transfer-" + Guid.NewGuid().ToString("N") + ".partial");
        long bytes = 0;
        try
        {
            var updates = Stopwatch.StartNew();
            long? total = expectedBytes is > 0 && expectedBytes.Value <= long.MaxValue ? (long)expectedBytes.Value : null;
            progress?.Report(new CopyProgress("Copying", 0, total));
            byte[] sourceHash;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true))
            {
                var buffer = new byte[128 * 1024];
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(60), cancellationToken)) > 0)
                {
                    if (count > maximumBytes - bytes)
                        throw new IOException("File exceeds the batch limit. No completed copy was saved.");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                    hash.AppendData(buffer, 0, count);
                    bytes += count;
                    if (updates.ElapsedMilliseconds >= 150)
                    {
                        progress?.Report(new CopyProgress("Copying", bytes, total));
                        updates.Restart();
                    }
                }
                await output.FlushAsync(cancellationToken);
                output.Flush(true);
                sourceHash = hash.GetHashAndReset();
            }
            if (bytes == 0)
                throw new IOException("The device returned an empty file.");
            if (expectedBytes is > 0 && (ulong)bytes != expectedBytes.Value)
                throw new IOException($"Size mismatch: device reported {expectedBytes} bytes, read {bytes}.");

            byte[] destinationHash;
            progress?.Report(new CopyProgress("Verifying saved copy", 0, bytes));
            long verifiedBytes = 0;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var verify = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true))
            {
                var buffer = new byte[128 * 1024];
                int count;
                while ((count = await verify.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, count);
                    verifiedBytes += count;
                    if (updates.ElapsedMilliseconds >= 150)
                    {
                        progress?.Report(new CopyProgress("Verifying saved copy", verifiedBytes, bytes));
                        updates.Restart();
                    }
                }
                destinationHash = hash.GetHashAndReset();
            }
            if (!CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
                throw new IOException("SHA-256 verification failed.");
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new CopyProgress("Verified", bytes, bytes));

            for (int i = 0; i < 10000; i++)
            {
                string candidate = Path.Combine(destinationDirectory, i == 0 ? finalName :
                    Path.GetFileNameWithoutExtension(finalName) + " (" + i + ")" + Path.GetExtension(finalName));
                try
                {
                    File.Move(tempPath, candidate, false);
                    return (candidate, bytes, Convert.ToHexString(sourceHash));
                }
                catch (IOException) when (File.Exists(candidate)) { }
            }
            throw new IOException("Too many files with the same name.");
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    internal static async Task<(string Path, long Bytes, string Hash)> CopyToBatchAsync(
        Stream source, string session, string fileName, ulong? expectedBytes, BatchLayout batches,
        CancellationToken cancellationToken, IProgress<CopyProgress>? progress = null)
    {
        var staged = await CopyVerifiedAsync(source, Path.Combine(session, ".incoming"), fileName,
            expectedBytes, cancellationToken, progress, BatchLayout.UsbBatchLimit);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            int batch = batches.Add(staged.Bytes);
            string folder = Path.Combine(session, $"Batch-{batch:D3}", "media");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, Guid.NewGuid().ToString("N")[..8] + "-" + SafeName(fileName));
            File.Move(staged.Path, path, false);
            return (path, staged.Bytes, staged.Hash);
        }
        finally
        {
            if (File.Exists(staged.Path)) File.Delete(staged.Path);
        }
    }

    internal static async Task AppendManifestAsync(string manifest, params string[] fields) =>
        await File.AppendAllTextAsync(manifest, Csv(fields) + Environment.NewLine, Encoding.UTF8);
}
