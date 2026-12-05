using System.Security.Cryptography;
using System.Text;

namespace IPhonePhotoTransfer;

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
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDirectory);
        string finalName = SafeName(fileName);
        string tempPath = Path.Combine(destinationDirectory, ".transfer-" + Guid.NewGuid().ToString("N") + ".partial");
        long bytes = 0;
        try
        {
            byte[] sourceHash;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true))
            {
                var buffer = new byte[128 * 1024];
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                    hash.AppendData(buffer, 0, count);
                    bytes += count;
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
            await using (var verify = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true))
                destinationHash = await SHA256.HashDataAsync(verify, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
                throw new IOException("SHA-256 verification failed.");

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

    internal static async Task AppendManifestAsync(string manifest, params string[] fields) =>
        await File.AppendAllTextAsync(manifest, Csv(fields) + Environment.NewLine, Encoding.UTF8);
}
