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

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 8 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var introduction = new Label
        {
            AutoSize = true, Dock = DockStyle.Fill,
            Text = "Copy photos and videos taken BEFORE the selected date. Newer items stay on the phone.\r\n" +
                   "Nothing is deleted. Capture dates can be missing or wrong; review the preview and copies before any manual deletion."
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
        buttons.Controls.Add(scan); buttons.Controls.Add(copy); buttons.Controls.Add(openFolder);
        layout.Controls.Add(buttons, 0, 5);
        layout.Controls.Add(log, 0, 6);
        layout.Controls.Add(status, 0, 7);

        refresh.Click += async (_, _) => await RefreshDevicesAsync();
        scan.Click += async (_, _) => await ScanAsync();
        copy.Click += async (_, _) => await CopyAsync();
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
        refresh.Enabled = !value;
        devices.Enabled = !value;
        cutoff.Enabled = !value;
        choose.Enabled = !value;
        scan.Enabled = !value;
        copy.Enabled = !value && currentScan?.Eligible.Count > 0;
    }

    private void WriteLog(string text)
    {
        log.AppendText(text + Environment.NewLine);
    }

    private async Task RefreshDevicesAsync()
    {
        SetBusy(true);
        try
        {
            InvalidateScan();
            devices.Items.Clear();
            var found = await PhoneScanner.FindDevicesAsync();
            foreach (var device in found) devices.Items.Add(device);
            if (devices.Items.Count > 0) devices.SelectedIndex = 0;
            WriteLog(found.Count == 0 ? "No portable storage devices found. Unlock and trust the iPhone, then retry." :
                $"Found {found.Count} portable storage device(s). Select your iPhone.");
        }
        catch (Exception ex) { WriteLog("Device discovery failed: " + ex.Message); }
        finally { SetBusy(false); }
    }

    private async Task ScanAsync()
    {
        if (devices.SelectedItem is not PhoneDevice phone) { MessageBox.Show(this, "Find and select your iPhone first."); return; }
        InvalidateScan();
        SetBusy(true);
        log.Clear();
        try
        {
            var result = await PhoneScanner.ScanAsync(phone, cutoff.Value.Date, text => status.Text = text);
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
            status.Text = "Review the preview, choose a destination, then copy.";
        }
        catch (Exception ex) { WriteLog("Scan failed: " + ex.Message); status.Text = "Scan failed."; }
        finally { SetBusy(false); }
    }

    private async Task CopyAsync()
    {
        if (currentScan == null || currentScan.Eligible.Count == 0) return;
        if (string.IsNullOrWhiteSpace(destination.Text) || !Directory.Exists(destination.Text))
        { MessageBox.Show(this, "Choose an existing destination folder first."); return; }
        string warning = $"Copy {currentScan.Eligible.Count} previewed files to a new folder under:\n{destination.Text}\n\n" +
            "The iPhone will not be modified. Keep it unlocked and connected. Some files may fail or be unavailable.";
        if (MessageBox.Show(this, warning, "Confirm copy", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        SetBusy(true);
        int copied = 0, failed = 0;
        string? manifest = null;
        try
        {
            string session = TransferEngine.CreateSessionDirectory(destination.Text);
            lastSession = session;
            openFolder.Enabled = true;
            string mediaFolder = Path.Combine(session, "media");
            manifest = Path.Combine(session, "manifest.csv");
            await File.WriteAllTextAsync(manifest, TransferEngine.Csv("status", "device path", "reported date local", "date property", "saved file", "bytes read", "sha256", "detail") + Environment.NewLine, Encoding.UTF8);
            await File.WriteAllLinesAsync(Path.Combine(session, "scan-warnings.txt"),
                new[] { $"Cutoff (exclusive): {cutoff.Value:yyyy-MM-dd}", $"Media: {currentScan.MediaCount}; eligible: {currentScan.Eligible.Count}; on/after cutoff: {currentScan.Newer}; date unavailable: {currentScan.UnknownDates}" }
                    .Concat(currentScan.Warnings), Encoding.UTF8);
            foreach (var item in currentScan.Eligible)
            {
                status.Text = $"Copying {copied + failed + 1} of {currentScan.Eligible.Count}: {item.RelativePath}";
                try
                {
                    using var randomAccess = await item.File.OpenReadAsync();
                    await using var source = randomAccess.AsStreamForRead();
                    var result = await TransferEngine.CopyVerifiedAsync(source, mediaFolder, item.File.Name, item.Size, CancellationToken.None);
                    await TransferEngine.AppendManifestAsync(manifest, "VERIFIED", item.RelativePath, item.Captured.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), item.DateProperty,
                        Path.GetRelativePath(session, result.Path), result.Bytes.ToString(), result.Hash, "Device stream matched saved file");
                    copied++;
                }
                catch (Exception ex)
                {
                    failed++;
                    WriteLog($"FAILED {item.RelativePath}: {ex.Message}");
                    await TransferEngine.AppendManifestAsync(manifest, "FAILED", item.RelativePath, item.Captured.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), item.DateProperty, "", "", "", ex.Message);
                }
            }
            WriteLog($"Finished: {copied} verified, {failed} failed. Output: {session}");
            WriteLog("Review the manifest and open files before considering manual deletion. iCloud Photos deletions sync to other devices.");
            status.Text = $"Finished: {copied} verified, {failed} failed. Nothing was deleted.";
        }
        catch (Exception ex)
        {
            WriteLog($"Transfer stopped: {ex.Message}. Completed files may be in {lastSession ?? "the destination"}; check the manifest and do not assume the transfer finished.");
            status.Text = "Transfer stopped. Review errors; nothing was deleted.";
        }
        finally { SetBusy(false); }
    }
}
