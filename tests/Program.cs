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
    Console.WriteLine("Transfer safety checks passed.");
}
finally { Directory.Delete(root, true); }

try
{
    var devices = await PhoneScanner.FindDevicesAsync();
    Console.WriteLine($"Portable-device discovery succeeded; {devices.Count} device(s) found.");
}
catch (Exception ex)
{
    Console.WriteLine("Portable-device discovery failed: " + ex);
    Environment.ExitCode = 1;
}
