using System.Diagnostics;
using System.Text;
using Windows.Storage.Streams;

namespace IPhonePhotoTransfer;

internal sealed class MainForm : Form
{
    private readonly ComboBox devices = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly Button refresh = new() { Text = "1. Find devices", AutoSize = true };
    private readonly DateTimePicker cutoff = new() { Format = DateTimePickerFormat.Short, Width = 140, Value = DateTime.Today.AddYears(-1) };
    private readonly TextBox destination = new() { ReadOnly = true, Dock = DockStyle.Fill };
    private readonly Button choose = new() { Text = "Choose folder...", AutoSize = true };
    private readonly Button scan = new() { Text = "2. Preview older media", AutoSize = true };
    private readonly Button copy = new() { Text = "3. Copy and verify", AutoSize = true, Enabled = false };
    private readonly Button openFolder = new() { Text = "Open transfer folder", AutoSize = true, Enabled = false };
    private readonly Button stop = new() { Text = "Stop", AutoSize = true, Enabled = false };
    private readonly ProgressBar overallProgress = new() { Dock = DockStyle.Fill, Height = 22, Maximum = 1000 };
    private readonly ProgressBar fileProgress = new() { Dock = DockStyle.Fill, Height = 22, Maximum = 1000 };
    private readonly Label progressText = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer heartbeat = new() { Interval = 500 };
    private readonly Stopwatch operationClock = new();
    private CancellationTokenSource? operationCancellation;
    private string activity = "";
    private TimeSpan lastUpdate;
    private readonly ListView preview = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoSize = true, Text = "Connect and unlock your iPhone, then trust this PC." };
    private ScanResult? currentScan;
    private string? lastSession;
    private bool busy;

    internal MainForm()
    {
        Text = "iPhone Photo Transfer";
        Width = 1000;
        Height = 750;
        MinimumSize = new Size(800, 600);
        StartPosition = FormStartPosition.CenterScreen;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 9 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var introduction = new Label
        {
            AutoSize = true, Dock = DockStyle.Fill,
            Text = "Copy photos and videos taken BEFORE the selected date. Newer items stay on the phone.\r\n" +
                   "Nothing is deleted. Copies are grouped into 15 GB batches to fit a nominal 16 GB USB stick.\r\n" +
                   "Save to your work PC first, then carry one Batch folder at a time. Use exFAT for videos over 4 GB."
        };
        layout.Controls.Add(introduction, 0, 0);

        var deviceRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        deviceRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        deviceRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        deviceRow.Controls.Add(devices, 0, 0); deviceRow.Controls.Add(refresh, 1, 0);
        layout.Controls.Add(deviceRow, 0, 1);
        var dateRow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        dateRow.Controls.Add(new Label { Text = "Taken before (exclusive):", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        dateRow.Controls.Add(cutoff);
        layout.Controls.Add(dateRow, 0, 2);
        var destRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3 };
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        destRow.Controls.Add(new Label { Text = "Save to:", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, 0, 0);
        destRow.Controls.Add(destination, 1, 0); destRow.Controls.Add(choose, 2, 0);
        layout.Controls.Add(destRow, 0, 3);

        preview.Columns.Add("Date reported", 145);
        preview.Columns.Add("Device path", 500);
        preview.Columns.Add("Size (bytes)", 120);
        layout.Controls.Add(preview, 0, 4);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        buttons.Controls.Add(scan); buttons.Controls.Add(copy); buttons.Controls.Add(stop); buttons.Controls.Add(openFolder);
        layout.Controls.Add(buttons, 0, 5);
        layout.Controls.Add(log, 0, 6);
        var progressPanel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 3 };
        progressPanel.Controls.Add(progressText, 0, 0);
        progressPanel.Controls.Add(overallProgress, 0, 1);
        progressPanel.Controls.Add(fileProgress, 0, 2);
        layout.Controls.Add(progressPanel, 0, 7);
        layout.Controls.Add(status, 0, 8);

        refresh.Click += async (_, _) => await RefreshDevicesAsync();
        scan.Click += async (_, _) => await ScanAsync();
        copy.Click += async (_, _) => await CopyAsync();
        stop.Click += (_, _) =>
        {
            operationCancellation?.Cancel();
            stop.Enabled = false;
            SetActivity("Stopping safely; keeping completed copies...");
        };
        heartbeat.Tick += (_, _) =>
        {
            var silence = operationClock.Elapsed - lastUpdate;
            string waiting = silence.TotalSeconds >= 15 ? " | Waiting for device/disk; no new progress for " + (int)silence.TotalSeconds + "s" : "";
            status.Text = $"{activity} | Elapsed {operationClock.Elapsed:hh\\:mm\\:ss}{waiting}";
        };
        FormClosed += (_, _) => { heartbeat.Dispose(); operationCancellation?.Dispose(); };
        Shown += async (_, _) => await RefreshDevicesAsync();
        choose.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Choose where to save verified copies (for example, a folder on D:)", UseDescriptionForTitle = true };
            if (dialog.ShowDialog(this) == DialogResult.OK) destination.Text = dialog.SelectedPath;
        };
        openFolder.Click += (_, _) =>
        {
            try { if (lastSession != null) Process.Start(new ProcessStartInfo(lastSession) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Unable to open folder", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };
        devices.SelectedIndexChanged += (_, _) => InvalidateScan();
        cutoff.ValueChanged += (_, _) => InvalidateScan();
        FormClosing += (_, e) =>
        {
            if (busy) { e.Cancel = true; MessageBox.Show(this, "Wait for the current operation to finish before closing."); }
        };
    }

    private void InvalidateScan()
    {
        currentScan = null;
        preview.Items.Clear();
        copy.Enabled = false;
    }

    private void SetBusy(bool value)
    {
        busy = value;
        if (value)
        {
            operationCancellation = new CancellationTokenSource();
            operationClock.Restart();
            lastUpdate = TimeSpan.Zero;
            overallProgress.Value = 0;
            fileProgress.Value = 0;
            overallProgress.Style = ProgressBarStyle.Marquee;
            fileProgress.Style = ProgressBarStyle.Marquee;
            progressText.Text = "Working... scan totals are not yet known.";
            heartbeat.Start();
        }
        else
        {
            heartbeat.Stop();
            operationClock.Stop();
            operationCancellation?.Dispose();
            operationCancellation = null;
            overallProgress.Style = ProgressBarStyle.Continuous;
            fileProgress.Style = ProgressBarStyle.Continuous;
        }
        stop.Enabled = value;
        refresh.Enabled = !value;
        devices.Enabled = !value;
        cutoff.Enabled = !value;
        choose.Enabled = !value;
        scan.Enabled = !value;
        copy.Enabled = !value && currentScan?.Eligible.Count > 0;
    }

    private void SetActivity(string text)
    {
        activity = text;
        lastUpdate = operationClock.Elapsed;
        status.Text = text;
    }

    private void WriteLog(string text)
    {
        log.AppendText(text + Environment.NewLine);
    }

    private async Task RefreshDevicesAsync()
    {
        SetBusy(true);
        SetActivity("Finding devices; waiting for Windows USB access...");
        try
        {
            InvalidateScan();
            devices.Items.Clear();
            var token = operationCancellation!.Token;
            var found = await Task.Run(() => PhoneScanner.FindDevicesAsync(token), token);
            foreach (var device in found) devices.Items.Add(device);
            if (devices.Items.Count > 0)
                devices.SelectedIndex = Math.Max(0, found.FindIndex(d => d.Name.Contains("iPhone", StringComparison.OrdinalIgnoreCase)));
            WriteLog(found.Count == 0 ? "No portable storage devices found. Unlock and trust the iPhone, then retry." :
                $"Found {found.Count} portable storage device(s). Select your iPhone.");
            SetActivity(found.Count == 0 ? "No device detected. Unlock, reconnect, then click Find devices." : "Device discovery finished. Select the iPhone and preview.");
            progressText.Text = $"{found.Count} portable device(s) detected.";
        }
        catch (OperationCanceledException) { SetActivity("Device discovery stopped."); progressText.Text = "Stopped."; }
        catch (Exception ex) { WriteLog("Device discovery failed: " + ex.Message); SetActivity("Device discovery failed. See the error above."); progressText.Text = "Failed."; }
        finally { SetBusy(false); }
    }

    private async Task ScanAsync()
    {
        if (devices.SelectedItem is not PhoneDevice phone) { MessageBox.Show(this, "Find and select your iPhone first."); return; }
        InvalidateScan();
        SetBusy(true);
        log.Clear();
        SetActivity("Starting scan; looking for camera storage...");
        try
        {
            var token = operationCancellation!.Token;
            var scanProgress = new Progress<string>(text =>
            {
                SetActivity(text);
                progressText.Text = text;
            });
            var selectedDate = cutoff.Value.Date;
            var result = await Task.Run(() => PhoneScanner.ScanAsync(phone, selectedDate, scanProgress, token), token);
            currentScan = result;
            preview.BeginUpdate();
            try
            {
                foreach (var item in result.Eligible)
                    preview.Items.Add(new ListViewItem(new[] { item.Captured.LocalDateTime.ToString("yyyy-MM-dd HH:mm"), item.RelativePath, item.Size?.ToString() ?? "unknown" }));
            }
            finally { preview.EndUpdate(); }
            WriteLog($"Found {result.MediaCount} supported media files: {result.Eligible.Count} older, {result.Newer} on/after cutoff, {result.UnknownDates} with unavailable dates (skipped).");
            foreach (string warning in result.Warnings) WriteLog("WARNING: " + warning);
            WriteLog("The preview reflects only files and dates exposed over USB, not necessarily the complete Photos library.");
            if (result.Incomplete)
            {
                WriteLog("INCOMPLETE SCAN: only the items shown were checked. Other files and folders may be missing. Do not delete anything from the iPhone.");
                progressText.Text = $"INCOMPLETE scan: {result.MediaCount:N0} media checked, {result.Eligible.Count:N0} eligible. See warnings.";
                SetActivity(result.Eligible.Count > 0
                    ? "Scan incomplete. Review warnings; you can copy the items found, but this is not a complete backup."
                    : "Scan incomplete; no eligible items found. See warnings, reconnect and try again.");
            }
            else
            {
                progressText.Text = $"Scan finished: {result.MediaCount:N0} media checked, {result.Eligible.Count:N0} eligible, {result.UnknownDates:N0} missing dates.";
                overallProgress.Value = 1000;
                SetActivity(result.Eligible.Count > 0 ? "Review the preview, choose a destination on this PC, then copy." :
                    "No eligible files found. Check warnings and missing dates; nothing was copied.");
            }
        }
        catch (OperationCanceledException) { WriteLog("Scan stopped. Partial preview discarded; nothing was copied."); SetActivity("Scan stopped."); progressText.Text = "Stopped."; }
        catch (Exception ex) { WriteLog("Scan failed: " + ex.Message); SetActivity("Scan failed. See the error above; reconnect and retry."); progressText.Text = "Failed."; }
        finally { SetBusy(false); }
    }

    private async Task CopyAsync()
    {
        if (currentScan == null || currentScan.Eligible.Count == 0) return;
        if (string.IsNullOrWhiteSpace(destination.Text) || !Directory.Exists(destination.Text))
        { MessageBox.Show(this, "Choose an existing destination folder first."); return; }
        string warning = (currentScan.Incomplete ? "WARNING: THE SCAN IS INCOMPLETE. Many photos and videos may be missing. Copying these items is not a complete backup. Do not delete items from your iPhone.\n\n" : "") +
            $"Copy {currentScan.Eligible.Count} previewed files to a new folder under:\n{destination.Text}\n\n" +
            "Files will be grouped into Batch-001, Batch-002, etc., each with at most 15 GB of media for a 16 GB USB stick. Copy these folders one at a time from this PC to your main PC. Files larger than 15 GB will fail, not be split.\n\n" +
            "The iPhone will not be modified. Keep it unlocked and connected.";
        if (MessageBox.Show(this, warning, "Confirm copy", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        SetBusy(true);
        SetActivity("Preparing transfer folders...");
        lastSession = null;
        int copied = 0, failed = 0;
        long copiedBytes = 0;
        int processed = 0;
        var batches = new BatchLayout();
        var token = operationCancellation!.Token;
        overallProgress.Style = ProgressBarStyle.Continuous;
        openFolder.Enabled = false;
        string? manifest = null;
        try
        {
            string session = TransferEngine.CreateSessionDirectory(destination.Text);
            lastSession = session;
            openFolder.Enabled = true;
            manifest = Path.Combine(session, "manifest.csv");
            string header = TransferEngine.Csv("status", "device path", "reported date local", "date property", "saved file", "bytes read", "sha256", "detail") + Environment.NewLine;
            await File.WriteAllTextAsync(manifest, header, Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(session, "USB-INSTRUCTIONS.txt"),
                "Copy one entire Batch-NNN folder to your empty 16 GB USB stick, then to the main PC. Each batch has at most 15,000,000,000 bytes of media, leaving room for filesystem overhead.\r\n" +
                "Use exFAT if any file is larger than 4 GB (FAT32 cannot store it). Check the stick has enough free space; do not format or erase a stick with needed data.\r\n" +
                "Each batch includes its own manifest. USB copies are not verified by this app: verify them on the main PC and keep the work-PC backup. Nothing on the iPhone was deleted.\r\n", Encoding.UTF8);
            await File.WriteAllLinesAsync(Path.Combine(session, "scan-warnings.txt"),
                new[] { $"Scan status: {(currentScan.Incomplete ? "INCOMPLETE - files and folders may be missing; do not delete iPhone items" : "completed")}", $"Cutoff (exclusive): {cutoff.Value:yyyy-MM-dd}", $"Media: {currentScan.MediaCount}; eligible: {currentScan.Eligible.Count}; on/after cutoff: {currentScan.Newer}; date unavailable: {currentScan.UnknownDates}" }
                    .Concat(currentScan.Warnings), Encoding.UTF8);
            foreach (var item in currentScan.Eligible)
            {
                token.ThrowIfCancellationRequested();
                SetActivity($"Opening file {processed + 1} of {currentScan.Eligible.Count}: {item.RelativePath}");
                fileProgress.Style = ProgressBarStyle.Marquee;
                var byteProgress = new Progress<CopyProgress>(update =>
                {
                    SetActivity($"{update.Phase}: {item.File.Name}");
                    fileProgress.Style = update.Total is > 0 ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
                    fileProgress.Value = update.Total is > 0 ? (int)Math.Clamp(update.Bytes * 1000.0 / update.Total.Value, 0, 1000) : 0;
                    progressText.Text = $"Overall: {processed}/{currentScan.Eligible.Count} files processed, {copiedBytes / 1e9:F2} GB verified | {update.Phase}: {update.Bytes / 1e6:F1} MB" +
                        (update.Total is > 0 ? $" / {update.Total.Value / 1e6:F1} MB" : " (size unknown)");
                });
                try
                {
                    var result = await Task.Run(async () =>
                    {
                        using var randomAccess = await PhoneScanner.DeviceOperationAsync(() => item.File.OpenReadAsync(), token);
                        await using var source = randomAccess.AsStreamForRead();
                        return await TransferEngine.CopyToBatchAsync(source, session, item.File.Name, item.Size, batches, token, byteProgress);
                    }, token);
                    string batchDirectory = Path.GetDirectoryName(Path.GetDirectoryName(result.Path))!;
                    string batchManifest = Path.Combine(batchDirectory, "manifest.csv");
                    if (!File.Exists(batchManifest)) await File.WriteAllTextAsync(batchManifest, header, Encoding.UTF8);
                    await TransferEngine.AppendManifestAsync(batchManifest, "VERIFIED", item.RelativePath, item.Captured.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), item.DateProperty,
                        Path.GetRelativePath(batchDirectory, result.Path), result.Bytes.ToString(), result.Hash, "Device stream matched saved file; later USB copies must be checked separately");
                    await TransferEngine.AppendManifestAsync(manifest, "VERIFIED", item.RelativePath, item.Captured.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), item.DateProperty,
                        Path.GetRelativePath(session, result.Path), result.Bytes.ToString(), result.Hash, "Device stream matched saved file");
                    copied++;
                    copiedBytes += result.Bytes;
                    WriteLog($"VERIFIED {Path.GetRelativePath(session, result.Path)} ({result.Bytes:N0} bytes)");
                }
                catch (OperationCanceledException)
                {
                    await TransferEngine.AppendManifestAsync(manifest, "CANCELLED", item.RelativePath, "", "", "", "", "", "Stopped by user; inspect any saved files and manifest before reuse.");
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    WriteLog($"FAILED {item.RelativePath}: {ex.Message}");
                    await TransferEngine.AppendManifestAsync(manifest, "FAILED", item.RelativePath, item.Captured.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), item.DateProperty, "", "", "", ex.Message);
                }
                processed++;
                overallProgress.Value = (int)(processed * 1000L / currentScan.Eligible.Count);
            }
            WriteLog($"Finished: {copied} verified, {failed} failed. Output: {session}");
            WriteLog("Review the manifest and open files before considering manual deletion. iCloud Photos deletions sync to other devices.");
            progressText.Text = $"Finished: {copied} verified, {failed} failed, {copiedBytes / 1e9:F2} GB in numbered batches.";
            SetActivity($"Finished: {copied} verified, {failed} failed. Nothing was deleted.");
        }
        catch (OperationCanceledException)
        {
            WriteLog($"Transfer stopped by you: {copied} verified, {failed} failed. Keep completed batches and review {lastSession}. Nothing was deleted.");
            SetActivity("Transfer stopped. Completed copies were kept; remaining files were not copied.");
            progressText.Text = $"Stopped: {copied} verified, {failed} failed.";
        }
        catch (Exception ex)
        {
            WriteLog($"Transfer stopped: {ex.Message}. Completed files may be in {lastSession ?? "the destination"}; check the manifest and do not assume the transfer finished.");
            SetActivity("Transfer stopped. Review errors; nothing was deleted.");
            progressText.Text = "Failed; completed copies may be present.";
        }
        finally { SetBusy(false); }
    }
}
