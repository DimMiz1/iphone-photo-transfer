using System.Diagnostics;
using System.Runtime.InteropServices;

namespace IPhonePhotoTransfer;

internal sealed class MainForm : Form
{
    private const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001;
    private static readonly string SettingsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iPhonePhotoTransfer", "settings.txt");

    private readonly ComboBox devices = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly Button refresh = new() { Text = "Refresh", AutoSize = true };
    private readonly DateTimePicker cutoff = new() { Format = DateTimePickerFormat.Custom, CustomFormat = "d MMMM yyyy", Width = 200, Value = DateTime.Today.AddYears(-1) };
    private readonly TextBox destination = new() { Dock = DockStyle.Fill };
    private readonly Button choose = new() { Text = "Choose...", AutoSize = true };
    private readonly Label savedIn = new() { AutoSize = true, ForeColor = SystemColors.GrayText, UseMnemonic = false };
    private readonly Button start = new() { Text = "Start", AutoSize = true, MinimumSize = new Size(150, 44) };
    private readonly Button stop = new() { Text = "Stop", AutoSize = true, MinimumSize = new Size(90, 44), Enabled = false };
    private readonly Button openFolder = new() { Text = "Open folder", AutoSize = true, MinimumSize = new Size(110, 44) };
    private readonly Button freeSpace = new() { Text = "Free up iPhone space...", AutoSize = true, MinimumSize = new Size(170, 44) };
    private readonly Label overallText = new() { AutoSize = true, Text = "Ready.", UseMnemonic = false };
    private readonly ProgressBar overallBar = new() { Dock = DockStyle.Fill, Height = 26, Maximum = 1000 };
    private readonly Label fileText = new() { AutoSize = true, Text = " ", UseMnemonic = false };
    private readonly ProgressBar fileBar = new() { Dock = DockStyle.Fill, Height = 16, Maximum = 1000 };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoSize = true, UseMnemonic = false };
    private readonly System.Windows.Forms.Timer heartbeat = new() { Interval = 500 };
    private readonly Stopwatch clock = new();
    private TimeSpan lastUpdate;
    private CancellationTokenSource? cancellation;
    private JobResult? lastResult;
    private DateTime lastCutoff;
    private bool busy;
    private bool closeWhenDone;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    internal MainForm()
    {
        Text = "iPhone Photo Transfer";
        Width = 900;
        Height = 720;
        MinimumSize = new Size(760, 600);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9.5f);
        start.Font = new Font(Font.FontFamily, 12f, FontStyle.Bold);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(layout);
        void Row(Control control, SizeType size = SizeType.AutoSize, float height = 0)
        {
            layout.RowStyles.Add(new RowStyle(size, height));
            layout.Controls.Add(control, 0, layout.RowStyles.Count - 1);
        }

        Row(new Label
        {
            AutoSize = true,
            UseMnemonic = false,
            Text = "1. Plug in the iPhone with a USB cable, unlock it and tap Trust. Set Auto-Lock to Never so it stays unlocked\r\n" +
                   "    (iPhone Settings > Display & Brightness > Auto-Lock).\r\n" +
                   "2. Pick a date. Photos and videos taken BEFORE that date are copied. Newer ones are not touched.\r\n" +
                   "3. Click Start. Files are copied, checked (SHA-256) and split into 15 GB folders for a 16 GB USB stick.\r\n" +
                   "    If it stops for any reason, click Start again: it continues where it left off.",
            Margin = new Padding(0, 0, 0, 10)
        });

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 6) };
        grid.Controls.Add(Caption("iPhone:"), 0, 0);
        grid.Controls.Add(devices, 1, 0);
        grid.Controls.Add(refresh, 2, 0);
        grid.Controls.Add(Caption("Copy items taken before:"), 0, 1);
        grid.Controls.Add(cutoff, 1, 1);
        grid.Controls.Add(Caption("Save on this PC in:"), 0, 2);
        grid.Controls.Add(destination, 1, 2);
        grid.Controls.Add(choose, 2, 2);
        grid.Controls.Add(savedIn, 1, 3);
        Row(grid);

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 8) };
        buttons.Controls.AddRange(new Control[] { start, stop, openFolder, freeSpace });
        Row(buttons);
        Row(overallText);
        Row(overallBar);
        Row(fileText);
        Row(fileBar);
        Row(log, SizeType.Percent, 100);
        Row(status);

        LoadSettings();
        UpdateSavedIn();
        destination.TextChanged += (_, _) => UpdateSavedIn();
        refresh.Click += async (_, _) => await RefreshDevicesAsync();
        choose.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Where should the photos be saved on this PC?", UseDescriptionForTitle = true };
            if (Directory.Exists(destination.Text)) dialog.SelectedPath = destination.Text;
            if (dialog.ShowDialog(this) == DialogResult.OK) destination.Text = dialog.SelectedPath;
        };
        start.Click += async (_, _) => await StartAsync();
        stop.Click += (_, _) =>
        {
            stop.Enabled = false;
            cancellation?.Cancel();
            SetStatus("Stopping after the current step...");
        };
        openFolder.Click += (_, _) =>
        {
            string root = TransferRoot();
            if (!Directory.Exists(root)) root = destination.Text;
            if (Directory.Exists(root)) Process.Start(new ProcessStartInfo("explorer.exe", "\"" + root + "\"") { UseShellExecute = true });
            else MessageBox.Show(this, "The folder does not exist yet. Click Start first.", Text);
        };
        freeSpace.Click += (_, _) => ShowFreeSpaceGuide();
        heartbeat.Tick += (_, _) =>
        {
            if (!busy) return;
            var silence = clock.Elapsed - lastUpdate;
            status.Text = $"Working... {clock.Elapsed:h\\:mm\\:ss} elapsed. " + (silence.TotalSeconds >= 10
                ? $"Waiting for the iPhone ({(int)silence.TotalSeconds}s with no reply). Keep it unlocked and plugged in."
                : "Keep the iPhone unlocked and plugged in.");
        };
        Shown += async (_, _) => await RefreshDevicesAsync();
        FormClosing += (_, e) =>
        {
            if (!busy) return;
            e.Cancel = true;
            if (MessageBox.Show(this, "Stop the transfer and close? Finished copies are kept, and Start continues later.",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                closeWhenDone = true;
                cancellation?.Cancel();
            }
        };
        SetStatus("Connect and unlock your iPhone.");
    }

    private string TransferRoot() => Path.Combine(destination.Text.Trim(), TransferJob.FolderName);

    private void UpdateSavedIn() =>
        savedIn.Text = string.IsNullOrWhiteSpace(destination.Text) ? "" : $"Files go to {TransferRoot()}\\Batch-001, Batch-002, ...";

    private void LoadSettings()
    {
        try
        {
            foreach (string line in File.ReadAllLines(SettingsFile))
            {
                if (line.StartsWith("destination=")) destination.Text = line["destination=".Length..];
                if (line.StartsWith("cutoff=") && DateTime.TryParse(line["cutoff=".Length..], out var saved) &&
                    saved >= cutoff.MinDate && saved <= cutoff.MaxDate) cutoff.Value = saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (string.IsNullOrWhiteSpace(destination.Text))
        {
            var d = DriveInfo.GetDrives().FirstOrDefault(x => x.Name.StartsWith("D", StringComparison.OrdinalIgnoreCase) && x.DriveType == DriveType.Fixed && x.IsReady);
            destination.Text = d?.RootDirectory.FullName ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
            File.WriteAllText(SettingsFile, $"destination={destination.Text.Trim()}\r\ncutoff={cutoff.Value:yyyy-MM-dd}\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task RefreshDevicesAsync()
    {
        if (busy) return;
        refresh.Enabled = false;
        SetStatus("Looking for the iPhone...");
        try
        {
            var found = await Task.Run(PhoneSession.FindDevices);
            devices.Items.Clear();
            foreach (var device in found) devices.Items.Add(device);
            if (found.Count == 0)
            {
                SetStatus("No iPhone found. Plug it in, unlock it, tap Trust, then click Refresh. " +
                    "If it still does not appear, install \"Apple Devices\" from the Microsoft Store.");
                return;
            }
            devices.SelectedItem = found.FirstOrDefault(d => d.Name.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains("Apple", StringComparison.OrdinalIgnoreCase)) ?? found[0];
            SetStatus("Found " + devices.SelectedItem + ". Pick the date and click Start.");
        }
        catch (Exception ex)
        {
            SetStatus("Could not list devices: " + ex.Message);
        }
        finally
        {
            refresh.Enabled = true;
        }
    }

    private async Task StartAsync()
    {
        if (devices.SelectedItem is not PhoneDevice phone)
        {
            await RefreshDevicesAsync();
            if (devices.SelectedItem is not PhoneDevice found) return;
            phone = found;
        }
        string target = destination.Text.Trim();
        if (target.Length == 0 || !Directory.Exists(target))
        {
            MessageBox.Show(this, "Choose an existing folder to save into (for example D:\\).", Text);
            return;
        }
        SaveSettings();
        DateTime date = cutoff.Value.Date;
        lastCutoff = date;
        lastResult = null;
        cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        SetBusy(true);
        log.Clear();
        Log($"Started. Copying photos and videos taken before {date:d MMMM yyyy} to {Path.Combine(target, TransferJob.FolderName)}");
        SetThreadExecutionState(EsContinuous | EsSystemRequired);
        var progress = new Progress<JobStatus>(ShowProgress);
        var logger = new Progress<string>(Log);
        PhoneSession? session = null;
        string? error = null;
        try
        {
            ShowProgress(new JobStatus("Connecting to the iPhone...", null, null, null));
            session = await Task.Run(() => PhoneSession.Open(phone), token).WaitAsync(TimeSpan.FromSeconds(60), token);
            var connected = session;
            lastResult = await TransferJob.RunAsync((p, t) => connected.Scan(date, p, t), date, target, progress, logger, token);
        }
        catch (OperationCanceledException)
        {
            Log("Stopped. Click Start to continue.");
            ShowProgress(new JobStatus("Stopped.", " ", 0, 0));
        }
        catch (Exception ex)
        {
            error = ex is TimeoutException ? "The iPhone did not answer. Unlock it, unplug and replug the cable, click Refresh, then Start." : ex.Message;
            Log("ERROR: " + error);
            ShowProgress(new JobStatus("Error: " + error, " ", 0, 0));
        }
        finally
        {
            if (session != null) _ = Task.Run(session.Dispose);
            SetThreadExecutionState(EsContinuous);
            SetBusy(false);
        }
        if (closeWhenDone) Close();
        else if (lastResult != null) Report(lastResult, date);
        else if (error != null) MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private void Report(JobResult result, DateTime date)
    {
        int total = result.Scan?.Eligible.Count ?? 0;
        string where = result.Root;
        if (result.Stopped)
        {
            ShowProgress(new JobStatus($"Stopped. {result.Copied:N0} files copied this time. Click Start to continue.", " ", Done(result), 0));
            return;
        }
        if (result.Scan != null && total == 0 && !result.Scan.Incomplete)
        {
            ShowProgress(new JobStatus($"No photos or videos taken before {date:d MMMM yyyy} were found on the iPhone.", " ", 1, 0));
            MessageBox.Show(this, $"Nothing to copy: the iPhone has no photos or videos taken before {date:d MMMM yyyy}.", Text);
            return;
        }
        if (result.Complete)
        {
            string summary = $"All {total:N0} files taken before {date:d MMMM yyyy} are copied and verified " +
                $"({result.Copied:N0} now, {result.AlreadyCopied:N0} earlier).";
            Log("DONE. " + summary);
            ShowProgress(new JobStatus("Done! " + summary, $"Saved in {result.LastBatch} Batch folder(s) of at most 15 GB in {where}", 1, 1));
            if (MessageBox.Show(this, summary + $"\r\n\r\nSaved in {result.LastBatch} Batch folder(s), each at most 15 GB:\r\n{where}\r\n\r\n" +
                    "Copy one Batch folder at a time to the USB stick and then to your main PC.\r\n\r\n" +
                    "Show how to delete these from the iPhone now?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                ShowFreeSpaceGuide();
            return;
        }
        string problem = result.Problem ?? (result.Scan?.Incomplete == true
            ? "Some iPhone folders could not be read."
            : $"{result.Failed:N0} file(s) failed.");
        ShowProgress(new JobStatus($"Not finished: {problem}", $"{result.Copied:N0} copied, {result.Failed:N0} failed. Click Start again to retry; finished files are skipped.", Done(result), 0));
        MessageBox.Show(this, problem + $"\r\n\r\n{result.Copied:N0} copied, {result.Failed:N0} failed.\r\n" +
            "Click Start again to retry; finished files are skipped.\r\nDo not delete anything from the iPhone yet.",
            Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static double Done(JobResult result) =>
        result.Scan is { Eligible.Count: > 0 } scan ? (double)(result.AlreadyCopied + result.Copied) / scan.Eligible.Count : 0;

    private void ShowFreeSpaceGuide()
    {
        DateTime date = lastResult != null ? lastCutoff : cutoff.Value.Date;
        using var dialog = new Form
        {
            Text = "Free up iPhone space", Width = 820, Height = 640, StartPosition = FormStartPosition.CenterParent,
            Font = Font, MinimizeBox = false
        };
        var text = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Text = Guide.FreeUpSpace(date, lastResult), Font = new Font(Font.FontFamily, 10f)
        };
        var panel = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };
        var icloud = new Button { Text = "Open iCloud Photos (option B)", AutoSize = true };
        icloud.Click += (_, _) => Process.Start(new ProcessStartInfo("https://www.icloud.com/photos") { UseShellExecute = true });
        panel.Controls.AddRange(new Control[] { close, icloud });
        dialog.Controls.Add(text);
        dialog.Controls.Add(panel);
        dialog.AcceptButton = close;
        dialog.Shown += (_, _) => text.SelectionLength = 0;
        dialog.ShowDialog(this);
    }

    private void ShowProgress(JobStatus update)
    {
        lastUpdate = clock.Elapsed;
        overallText.Text = update.Overall;
        if (update.File != null) fileText.Text = update.File;
        SetBar(overallBar, update.OverallFraction);
        SetBar(fileBar, update.FileFraction);
    }

    private static void SetBar(ProgressBar bar, double? fraction)
    {
        if (fraction is not double value)
        {
            if (bar.Style != ProgressBarStyle.Marquee) bar.Style = ProgressBarStyle.Marquee;
            return;
        }
        if (bar.Style != ProgressBarStyle.Continuous) bar.Style = ProgressBarStyle.Continuous;
        bar.Value = (int)Math.Round(Math.Clamp(value, 0, 1) * bar.Maximum);
    }

    private void SetBusy(bool value)
    {
        busy = value;
        start.Enabled = refresh.Enabled = choose.Enabled = destination.Enabled = cutoff.Enabled = devices.Enabled = !value;
        freeSpace.Enabled = !value;
        stop.Enabled = value;
        if (value)
        {
            clock.Restart();
            lastUpdate = TimeSpan.Zero;
            heartbeat.Start();
        }
        else
        {
            heartbeat.Stop();
            clock.Stop();
            if (overallBar.Style == ProgressBarStyle.Marquee) SetBar(overallBar, 0);
            if (fileBar.Style == ProgressBarStyle.Marquee) SetBar(fileBar, 0);
            SetStatus($"Finished after {clock.Elapsed:h\\:mm\\:ss}.");
        }
    }

    private void SetStatus(string text) => status.Text = text;

    private void Log(string line)
    {
        log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}\r\n");
    }
}
