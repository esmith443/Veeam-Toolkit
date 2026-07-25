using System.Diagnostics;
using VeeamDiagCollector.Core;

namespace VeeamDiagCollector.UI;

/// <summary>Diagnostic collection tab.</summary>
public sealed class CollectPanel : UserControl
{
    private readonly CheckedListBox _categoryList = new();
    private readonly Label _description = new();

    private readonly NumericUpDown _maxFileMb = new();
    private readonly NumericUpDown _maxAgeDays = new();
    private readonly NumericUpDown _maxTotalMb = new();
    private readonly NumericUpDown _eventDays = new();

    private readonly TextBox _outputFolder = new();
    private readonly Button _browse = new();
    private readonly ProgressBar _progress = new();
    private readonly Label _status = new();
    private readonly TextBox _log = new();
    private readonly Button _run = new();
    private readonly Button _cancel = new();
    private readonly Button _openFolder = new();

    private CancellationTokenSource? _cts;
    private string? _lastArtifactPath;

    /// <summary>True while a collection is in flight; the shell checks this on close.</summary>
    public bool IsBusy => _cts is not null;

    public CollectPanel()
    {
        Dock = DockStyle.Fill;

        Controls.Add(BuildLayout());
        PopulateCategories();
        _outputFolder.Text = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

        AppendLog($"Veeam Toolkit {typeof(CollectPanel).Assembly.GetName().Version}");
        AppendLog($"Running as {Environment.UserDomainName}\\{Environment.UserName} on {Environment.MachineName}");
        AppendLog("Ready. Review the selections and limits, then click Collect Diagnostics.");
    }

    public void RequestCancel() => _cts?.Cancel();

    // -----------------------------------------------------------------------
    // Layout
    // -----------------------------------------------------------------------
    private Control BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(12)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        // Tall enough that all eight categories, the description line and the
        // select buttons fit without the list needing to scroll. DPI-scaled for
        // the same reason as the window itself.
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(310)));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // limits
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // output
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // log
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // progress
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // buttons

        root.Controls.Add(BuildCategoryGroup(), 0, 0);
        root.Controls.Add(BuildLimitsGroup(), 0, 1);
        root.Controls.Add(BuildOutputGroup(), 0, 2);
        root.Controls.Add(BuildLogGroup(), 0, 3);
        root.Controls.Add(BuildProgressPanel(), 0, 4);
        root.Controls.Add(BuildButtonPanel(), 0, 5);
        return root;
    }

    private Control BuildCategoryGroup()
    {
        var group = new GroupBox { Text = "What to collect", Dock = DockStyle.Fill, Padding = new Padding(8) };

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _categoryList.Dock = DockStyle.Fill;
        _categoryList.CheckOnClick = true;
        _categoryList.IntegralHeight = false;
        _categoryList.SelectedIndexChanged += (_, _) => ShowDescription();

        _description.Dock = DockStyle.Fill;
        _description.ForeColor = SystemColors.GrayText;
        _description.Padding = new Padding(2, 4, 2, 4);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
        buttons.Controls.Add(MakeButton("Select all", (_, _) => SetAll(true)));
        buttons.Controls.Add(MakeButton("Select none", (_, _) => SetAll(false)));

        layout.Controls.Add(_categoryList, 0, 0);
        layout.Controls.Add(_description, 0, 1);
        layout.Controls.Add(buttons, 0, 2);
        group.Controls.Add(layout);
        return group;
    }

    private Control BuildLimitsGroup()
    {
        var group = new GroupBox
        {
            Text = "Limits (guard against multi-gigabyte log trees)",
            Dock = DockStyle.Fill,
            AutoSize = true,
            Padding = new Padding(8)
        };

        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };

        flow.Controls.Add(LabelledNumeric(_maxFileMb, "Max file size (MB):", 1, 10000, 150));
        flow.Controls.Add(LabelledNumeric(_maxAgeDays, "Max file age (days, 0 = all):", 0, 3650, 30));
        flow.Controls.Add(LabelledNumeric(_maxTotalMb, "Max total size (MB):", 64, 102400, 4096));
        flow.Controls.Add(LabelledNumeric(_eventDays, "Event log window (days):", 1, 365, 14));

        group.Controls.Add(flow);
        return group;
    }

    private Control BuildOutputGroup()
    {
        var group = new GroupBox { Text = "Output", Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(8) };

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, AutoSize = true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var label = new Label { Text = "Save zip to:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 6, 3) };
        _outputFolder.Dock = DockStyle.Fill;
        _outputFolder.Margin = new Padding(3, 4, 6, 3);

        _browse.Text = "Browse…";
        _browse.Width = 90;
        _browse.Click += OnBrowse;

        layout.Controls.Add(label, 0, 0);
        layout.Controls.Add(_outputFolder, 1, 0);
        layout.Controls.Add(_browse, 2, 0);
        group.Controls.Add(layout);
        return group;
    }

    private Control BuildLogGroup()
    {
        var group = new GroupBox { Text = "Activity", Dock = DockStyle.Fill, Padding = new Padding(8) };

        _log.Dock = DockStyle.Fill;
        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.WordWrap = false;
        _log.BackColor = Color.FromArgb(30, 30, 30);
        _log.ForeColor = Color.Gainsboro;
        _log.Font = new Font("Consolas", 9F);
        _log.BorderStyle = BorderStyle.None;

        group.Controls.Add(_log);
        return group;
    }

    private Control BuildProgressPanel()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, AutoSize = true };

        _progress.Dock = DockStyle.Fill;
        _progress.Height = 20;
        _progress.Margin = new Padding(3, 6, 3, 3);

        _status.Dock = DockStyle.Fill;
        _status.AutoSize = true;
        _status.Text = "Ready.";

        panel.Controls.Add(_progress, 0, 0);
        panel.Controls.Add(_status, 0, 1);
        return panel;
    }

    private Control BuildButtonPanel()
    {
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0, 6, 0, 0)
        };

        _run.Text = "Collect Diagnostics";
        _run.Size = new Size(170, 34);
        _run.Font = new Font(Font, FontStyle.Bold);
        _run.Click += OnRun;

        _cancel.Text = "Cancel";
        _cancel.Size = new Size(100, 34);
        _cancel.Enabled = false;
        _cancel.Click += (_, _) =>
        {
            _cancel.Enabled = false;
            _status.Text = "Cancelling…";
            _cts?.Cancel();
        };

        _openFolder.Text = "Show result";
        _openFolder.Size = new Size(120, 34);
        _openFolder.Enabled = false;
        _openFolder.Click += (_, _) => RevealLastArtifact();

        flow.Controls.Add(_run);
        flow.Controls.Add(_cancel);
        flow.Controls.Add(_openFolder);
        return flow;
    }

    /// <summary>AutoSize so captions are never clipped — see ServicesPanel.MakeButton.</summary>
    private static Button MakeButton(string text, EventHandler onClick)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(92, 26),
            Padding = new Padding(8, 2, 8, 2)
        };
        b.Click += onClick;
        return b;
    }

    private static Control LabelledNumeric(NumericUpDown numeric, string caption, int min, int max, int value)
    {
        numeric.Minimum = min;
        numeric.Maximum = max;
        numeric.Value = value;
        numeric.Increment = 10;
        numeric.Width = 80;
        numeric.ThousandsSeparator = true;

        var panel = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 18, 0) };
        panel.Controls.Add(new Label { Text = caption, AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
        panel.Controls.Add(numeric);
        return panel;
    }

    // -----------------------------------------------------------------------
    // Behaviour
    // -----------------------------------------------------------------------
    private void PopulateCategories()
    {
        foreach (var category in CategoryRegistry.All)
            _categoryList.Items.Add(new CategoryItem(category), category.DefaultEnabled);

        if (_categoryList.Items.Count > 0) _categoryList.SelectedIndex = 0;
    }

    private void ShowDescription()
    {
        _description.Text = _categoryList.SelectedItem is CategoryItem item ? item.Category.Description : "";
    }

    private void SetAll(bool checkedState)
    {
        for (var i = 0; i < _categoryList.Items.Count; i++)
            _categoryList.SetItemChecked(i, checkedState);
    }

    private void OnBrowse(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Where should the diagnostic archive be saved?",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_outputFolder.Text)
                ? _outputFolder.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
            _outputFolder.Text = dialog.SelectedPath;
    }

    private async void OnRun(object? sender, EventArgs e)
    {
        var selected = _categoryList.CheckedItems.Cast<CategoryItem>().Select(i => i.Category).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Select at least one category to collect.",
                "Nothing selected", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var outputFolder = _outputFolder.Text.Trim();
        if (!Directory.Exists(outputFolder))
        {
            var create = MessageBox.Show(this,
                $"The output folder does not exist:\n\n{outputFolder}\n\nCreate it?",
                "Output folder", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

            if (create != DialogResult.Yes) return;
            try
            {
                Directory.CreateDirectory(outputFolder);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not create the folder:\n\n{ex.Message}",
                    "Output folder", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }

        var options = new CollectionOptions
        {
            MaxFileSizeMB = (int)_maxFileMb.Value,
            MaxAgeDays = (int)_maxAgeDays.Value,
            MaxTotalSizeMB = (int)_maxTotalMb.Value,
            EventLogDays = (int)_eventDays.Value,
            OutputFolder = outputFolder
        };

        SetBusy(true);
        _log.Clear();
        _progress.Style = ProgressBarStyle.Continuous;
        _progress.Maximum = selected.Count;
        _progress.Value = 0;

        _cts = new CancellationTokenSource();
        var stopwatch = Stopwatch.StartNew();

        // Progress<T> marshals back to this thread, so handlers can touch the UI directly.
        var progress = new Progress<ProgressUpdate>(update =>
        {
            _progress.Value = Math.Min(update.Completed, _progress.Maximum);
            _status.Text = $"{update.Message}  ({update.Completed}/{update.Total})";
        });
        var logProgress = new Progress<string>(AppendLog);

        try
        {
            var runner = new CollectionRunner(options, selected);
            var result = await runner.RunAsync(
                progress,
                message => ((IProgress<string>)logProgress).Report(message),
                _cts.Token);

            stopwatch.Stop();
            ReportResult(result, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            AppendLog("Cancelled by user. Nothing was written to the output folder.");
            _status.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            AppendLog($"!! Unexpected failure: {ex}");
            _status.Text = "Failed — see the activity log.";
            MessageBox.Show(this, ex.Message, "Collection failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
        }
    }

    private void ReportResult(CollectionResult result, TimeSpan elapsed)
    {
        var m = result.Manifest;
        AppendLog("");
        AppendLog($"Collected {m.CountOf(ItemStatus.Collected)} files " +
                  $"({Format.Bytes(m.TotalCollectedBytes)}) in {elapsed.TotalSeconds:0.0}s. " +
                  $"{m.CountOf(ItemStatus.Skipped)} skipped, {m.CountOf(ItemStatus.Failed)} failed.");

        if (result.Succeeded && result.ZipPath is not null)
        {
            _lastArtifactPath = result.ZipPath;
            _openFolder.Enabled = true;
            _status.Text = $"Done — {Path.GetFileName(result.ZipPath)}";
            _progress.Value = _progress.Maximum;

            if (m.CountOf(ItemStatus.Failed) > 0)
                AppendLog("Some items could not be read — see SUMMARY.txt inside the archive for the list.");
        }
        else
        {
            _lastArtifactPath = result.StagingPath;
            _openFolder.Enabled = result.StagingPath is not null;
            _status.Text = "Archive could not be created — staged files kept.";
        }
    }

    private void RevealLastArtifact()
    {
        if (string.IsNullOrEmpty(_lastArtifactPath)) return;

        try
        {
            if (File.Exists(_lastArtifactPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastArtifactPath}\"") { UseShellExecute = true });
            else if (Directory.Exists(_lastArtifactPath))
                Process.Start(new ProcessStartInfo(_lastArtifactPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open Explorer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void SetBusy(bool busy)
    {
        _run.Enabled = !busy;
        _cancel.Enabled = busy;
        _categoryList.Enabled = !busy;
        _browse.Enabled = !busy;
        _outputFolder.Enabled = !busy;
        _maxFileMb.Enabled = _maxAgeDays.Enabled = _maxTotalMb.Enabled = _eventDays.Enabled = !busy;
        Cursor = busy ? Cursors.AppStarting : Cursors.Default;
        if (busy) _openFolder.Enabled = false;
    }

    private void AppendLog(string message)
    {
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
    }

    private sealed record CategoryItem(Category Category)
    {
        public override string ToString() => Category.Name;
    }
}
