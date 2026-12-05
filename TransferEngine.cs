using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace IPhonePhotoTransfer;

internal record CopyProgress(string Phase, long Bytes, long? Total);

internal record SavedCopy(string Path, long Bytes, string Hash, int Batch);

internal sealed class BatchLayout
{
    // A nominal 16 GB stick needs space for formatting and manifest files.
    internal const long UsbBatchLimit = 15_000_000_000;
    internal long Limit { get; }
    internal int Number { get; private set; }
    internal long Bytes { get; private set; }

    internal BatchLayout(long limit = UsbBatchLimit, int number = 1, long bytes = 0)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (number < 1) throw new ArgumentOutOfRangeException(nameof(number));
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        Limit = limit;
        Number = number;
        Bytes = bytes;
    }

    internal int Add(long bytes)
    {
        if (bytes <= 0 || bytes > Limit)
            throw new IOException($"File cannot fit in a batch (maximum {Limit:N0} bytes).");
        if (bytes > Limit - Bytes) { Number++; Bytes = 0; }
        Bytes += bytes;
        return Number;
    }
}

/// <summary>Tracks verified copies in the transfer folder so a stopped transfer can continue without duplicates.</summary>
internal sealed class TransferRecord
{
    internal const string ManifestName = "manifest.csv";
    internal static readonly string Header = TransferEngine.Csv("status", "iPhone path", "date taken", "saved file", "bytes", "sha256", "detail");
    private const string DateFormat = "yyyy-MM-dd HH:mm:ss";
    private readonly HashSet<string> verified = new(StringComparer.OrdinalIgnoreCase);

    private TransferRecord(string root, BatchLayout batches)
    {
        Root = root;
        Batches = batches;
    }

    internal string Root { get; }
    internal string Manifest => Path.Combine(Root, ManifestName);
    internal BatchLayout Batches { get; private set; }
    internal int VerifiedCount => verified.Count;

    internal static string Key(DateTime captured, long size, string name) =>
        captured.ToString(DateFormat, CultureInfo.InvariantCulture) + "|" +
        size.ToString(CultureInfo.InvariantCulture) + "|" + Path.GetExtension(name).ToUpperInvariant();

    internal static string BatchFolder(int batch) => $"Batch-{batch:D3}";

    internal static TransferRecord Open(string root, long batchLimit = BatchLayout.UsbBatchLimit)
    {
        Directory.CreateDirectory(root);
        string incoming = Path.Combine(root, ".incoming");
        if (Directory.Exists(incoming))
            foreach (string leftover in Directory.EnumerateFiles(incoming))
                File.Delete(leftover); // Unplaced files are not in the manifest and will be copied again.

        var record = new TransferRecord(root, new BatchLayout(batchLimit));
        var batchBytes = new Dictionary<int, long>();
        if (File.Exists(record.Manifest))
        {
            foreach (string line in File.ReadLines(record.Manifest).Skip(1))
            {
                var fields = TransferEngine.ParseCsv(line);
                if (fields.Count < 5 || fields[0] != "VERIFIED") continue;
                if (!DateTime.TryParseExact(fields[2], DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var captured) ||
                    !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out long bytes))
                    continue;
                record.verified.Add(Key(captured, bytes, fields[1]));
                string first = fields[3].Split('\\', '/')[0];
                if (first.StartsWith("Batch-", StringComparison.OrdinalIgnoreCase) && int.TryParse(first[6..], out int batch) && batch > 0)
                    batchBytes[batch] = batchBytes.GetValueOrDefault(batch) + bytes;
            }
        }
        else
            File.WriteAllText(record.Manifest, Header + Environment.NewLine, Encoding.UTF8);

        if (batchBytes.Count > 0)
        {
            int last = batchBytes.Keys.Max();
            record.Batches = new BatchLayout(batchLimit, last, Math.Min(batchBytes[last], batchLimit));
        }
        return record;
    }

    internal bool Contains(PhoneItem item) => verified.Contains(item.Key);

    internal async Task AddVerifiedAsync(PhoneItem item, SavedCopy copy)
    {
        string batchDirectory = Path.Combine(Root, BatchFolder(copy.Batch));
        string batchManifest = Path.Combine(batchDirectory, ManifestName);
        string date = item.Captured.ToString(DateFormat, CultureInfo.InvariantCulture);
        string bytes = copy.Bytes.ToString(CultureInfo.InvariantCulture);
        if (!File.Exists(batchManifest))
            await File.WriteAllTextAsync(batchManifest, Header + Environment.NewLine, Encoding.UTF8);
        await TransferEngine.AppendManifestAsync(batchManifest, "VERIFIED", item.DevicePath, date,
            Path.GetRelativePath(batchDirectory, copy.Path), bytes, copy.Hash, "Matched the iPhone data when saved on the first PC");
        await TransferEngine.AppendManifestAsync(Manifest, "VERIFIED", item.DevicePath, date,
            Path.GetRelativePath(Root, copy.Path), bytes, copy.Hash, "SHA-256 of the iPhone data matched the saved file");
        verified.Add(item.Key);
    }

    internal Task AddFailedAsync(PhoneItem item, string reason) =>
        TransferEngine.AppendManifestAsync(Manifest, "FAILED", item.DevicePath,
            item.Captured.ToString(DateFormat, CultureInfo.InvariantCulture), "",
            item.Size.ToString(CultureInfo.InvariantCulture), "", reason);
}

internal static class TransferEngine
{
    private const int BufferSize = 1024 * 1024;

    internal static bool IsOlder(DateTime captured, DateTime cutoff) => captured.Date < cutoff.Date;

    internal static string Csv(params string[] values) =>
        string.Join(",", values.Select(v => "\"" + v.Replace("\"", "\"\"") + "\""));

    internal static List<string> ParseCsv(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else current.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        fields.Add(current.ToString());
        return fields;
    }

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

    private static string MoveToUniqueName(string source, string folder, string name)
    {
        for (int i = 0; i < 10000; i++)
        {
            string candidate = Path.Combine(folder, i == 0 ? name :
                Path.GetFileNameWithoutExtension(name) + " (" + i + ")" + Path.GetExtension(name));
            try
            {
                File.Move(source, candidate, false);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate)) { }
        }
        throw new IOException("Too many files with the same name.");
    }

    internal static async Task<(string Path, long Bytes, string Hash)> CopyVerifiedAsync(
        Stream source, string destinationDirectory, string fileName, long? expectedBytes,
        CancellationToken cancellationToken, IProgress<CopyProgress>? progress = null,
        long maximumBytes = long.MaxValue)
    {
        if (expectedBytes is > 0 && expectedBytes.Value > maximumBytes)
            throw new IOException($"This file exceeds the {maximumBytes:N0}-byte batch limit. It was not copied.");
        Directory.CreateDirectory(destinationDirectory);
        string tempPath = Path.Combine(destinationDirectory, ".transfer-" + Guid.NewGuid().ToString("N") + ".partial");
        long bytes = 0;
        try
        {
            var updates = Stopwatch.StartNew();
            long? total = expectedBytes is > 0 ? expectedBytes : null;
            progress?.Report(new CopyProgress("Copying", 0, total));
            byte[] sourceHash;
            var buffer = new byte[BufferSize];
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, true))
            {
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
            if (expectedBytes is > 0 && bytes != expectedBytes.Value)
                throw new IOException($"Size mismatch: device reported {expectedBytes} bytes, read {bytes}.");

            byte[] destinationHash;
            progress?.Report(new CopyProgress("Verifying", 0, bytes));
            long verifiedBytes = 0;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var verify = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, true))
            {
                int count;
                while ((count = await verify.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, count);
                    verifiedBytes += count;
                    if (updates.ElapsedMilliseconds >= 150)
                    {
                        progress?.Report(new CopyProgress("Verifying", verifiedBytes, bytes));
                        updates.Restart();
                    }
                }
                destinationHash = hash.GetHashAndReset();
            }
            if (!CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
                throw new IOException("SHA-256 verification failed.");
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new CopyProgress("Verified", bytes, bytes));
            return (MoveToUniqueName(tempPath, destinationDirectory, SafeName(fileName)), bytes, Convert.ToHexString(sourceHash));
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    /// <summary>Copies and verifies one file, then places it in Batch-NNN\yyyy-MM under the transfer folder.</summary>
    internal static async Task<SavedCopy> CopyToBatchAsync(
        Stream source, string root, string fileName, DateTime captured, long? expectedBytes, BatchLayout batches,
        CancellationToken cancellationToken, IProgress<CopyProgress>? progress = null)
    {
        var staged = await CopyVerifiedAsync(source, Path.Combine(root, ".incoming"), fileName,
            expectedBytes, cancellationToken, progress, batches.Limit);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            int batch = batches.Add(staged.Bytes);
            string folder = Path.Combine(root, TransferRecord.BatchFolder(batch), captured.ToString("yyyy-MM", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(folder);
            string path = MoveToUniqueName(staged.Path, folder, SafeName(fileName));
            try
            {
                File.SetCreationTime(path, captured);
                File.SetLastWriteTime(path, captured);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            return new SavedCopy(path, staged.Bytes, staged.Hash, batch);
        }
        finally
        {
            if (File.Exists(staged.Path)) File.Delete(staged.Path);
        }
    }

    internal static async Task AppendManifestAsync(string manifest, params string[] fields) =>
        await File.AppendAllTextAsync(manifest, Csv(fields) + Environment.NewLine, Encoding.UTF8);
}
