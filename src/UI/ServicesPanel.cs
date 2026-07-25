using System.Text;
using VeeamDiagCollector.Services;

namespace VeeamDiagCollector.UI;

/// <summary>
/// Veeam service management tab: view state, and start/stop/restart in
/// dependency order with a guard against tearing down a running backup.
/// </summary>
public sealed class ServicesPanel : UserControl
{
    private readonly ListView _list = new();
    private readonly TextBox _filter = new();
    private readonly ComboBox _statusFilter = new();
    private readonly CheckBox _includeDatabase = new();
    private readonly CheckBox _autoRefresh = new();
    private readonly CheckBox _forceKill = new();
    private readonly NumericUpDown _stopTimeout = new();
    private readonly Label _summary = new();
    private readonly TextBox _log = new();
    private readonly Label _status = new();

    private readonly Button _start = new();
    private readonly Button _stop = new();
    private readonly Button _restart = new();
    private readonly Button _refresh = new();
    private readonly Button _cancel = new();

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 3000 };

    private List<VeeamServiceInfo> _services = new();
    private readonly HashSet<string> _checkedNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressCheckEvents;
    private CancellationTokenSource? _cts;

    public bool IsBusy => _cts is not null;

    public ServicesPanel()
    {
        Dock = DockStyle.Fill;
        Controls.Add(BuildLayout());

        _timer.Tick += (_, _) => { if (!IsBusy && _autoRefresh.Checked) RefreshStatuses(); };
        _timer.Start();

        ReloadServices(initial: true);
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
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // filters
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 65));   // grid
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // summary
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 35));   // log
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // status
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // buttons

        root.Controls.Add(BuildFilterBar(), 0, 0);
        root.Controls.Add(BuildList(), 0, 1);
        root.Controls.Add(BuildOptionsBar(), 0, 2);
        root.Controls.Add(BuildLogGroup(), 0, 3);
        root.Controls.Add(_status, 0, 4);
        root.Controls.Add(BuildButtonBar(), 0, 5);

        _status.Dock = DockStyle.Fill;
        _status.AutoSize = true;
        _status.Text = "Ready.";
        _status.Padding = new Padding(2, 4, 2, 2);

        return root;
    }

    private Control BuildFilterBar()
    {
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };

        flow.Controls.Add(new Label { Text = "Filter:", AutoSize = true, Margin = new Padding(0, 7, 4, 0) });

        _filter.Width = 200;
        _filter.Margin = new Padding(0, 3, 12, 3);
        _filter.TextChanged += (_, _) => RebuildList();
        flow.Controls.Add(_filter);

        _statusFilter.DropDownStyle = ComboBoxStyle.DropDownList;
        _statusFilter.Width = 120;
        _statusFilter.Margin = new Padding(0, 3, 12, 3);
        _statusFilter.Items.AddRange(new object[] { "All", "Running", "Stopped", "Problems only" });
        _statusFilter.SelectedIndex = 0;
        _statusFilter.SelectedIndexChanged += (_, _) => RebuildList();
        flow.Controls.Add(_statusFilter);

        _includeDatabase.Text = "Include database engine";
        _includeDatabase.AutoSize = true;
        _includeDatabase.Margin = new Padding(0, 5, 12, 0);
        _includeDatabase.CheckedChanged += (_, _) => ReloadServices(initial: false);
        flow.Controls.Add(_includeDatabase);

        _autoRefresh.Text = "Auto-refresh";
        _autoRefresh.AutoSize = true;
        _autoRefresh.Checked = true;
        _autoRefresh.Margin = new Padding(0, 5, 12, 0);
        flow.Controls.Add(_autoRefresh);

        flow.Controls.Add(MakeButton("Select all", (_, _) => SetAllChecked(true)));
        flow.Controls.Add(MakeButton("Select none", (_, _) => SetAllChecked(false)));
        flow.Controls.Add(MakeButton("Select core", (_, _) => SelectCore()));

        return flow;
    }

    private Control BuildList()
    {
        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.CheckBoxes = true;
        _list.FullRowSelect = true;
        _list.GridLines = true;
        _list.HideSelection = false;
        _list.MultiSelect = true;

        _list.Columns.Add("Display name", 260);
        _list.Columns.Add("Service name", 160);
        _list.Columns.Add("Status", 90);
        _list.Columns.Add("Start type", 130);
        _list.Columns.Add("Log on as", 180);

        _list.ItemChecked += (_, e) =>
        {
            if (_suppressCheckEvents) return;
            if (e.Item.Tag is not VeeamServiceInfo info) return;

            if (e.Item.Checked) _checkedNames.Add(info.Name);
            else _checkedNames.Remove(info.Name);

            UpdateSummary();
        };

        return _list;
    }

    private Control BuildOptionsBar()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, AutoSize = true };

        _summary.Dock = DockStyle.Fill;
        _summary.AutoSize = true;
        _summary.Padding = new Padding(2, 6, 2, 2);

        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };

        flow.Controls.Add(new Label { Text = "Stop timeout (s):", AutoSize = true, Margin = new Padding(0, 7, 4, 0) });

        _stopTimeout.Minimum = 5;
        _stopTimeout.Maximum = 900;
        _stopTimeout.Value = 120;
        _stopTimeout.Increment = 10;
        _stopTimeout.Width = 70;
        _stopTimeout.Margin = new Padding(0, 3, 18, 3);
        flow.Controls.Add(_stopTimeout);

        _forceKill.Text = "Force-kill the process if a service won't stop in time";
        _forceKill.AutoSize = true;
        _forceKill.ForeColor = Color.Firebrick;
        _forceKill.Margin = new Padding(0, 5, 0, 0);
        flow.Controls.Add(_forceKill);

        var tip = new ToolTip { AutoPopDelay = 20000, InitialDelay = 400 };
        tip.SetToolTip(_forceKill,
            "Terminates the service's host process when it fails to stop within the timeout.\r\n\r\n" +
            "This is an ungraceful kill — the service gets no chance to flush state, and for\r\n" +
            "VeeamBackupSvc that can leave the configuration database mid-transaction.\r\n\r\n" +
            "Processes hosting more than one service (shared svchost) are never killed.");

        panel.Controls.Add(_summary, 0, 0);
        panel.Controls.Add(flow, 0, 1);
        return panel;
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

    private Control BuildButtonBar()
    {
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 6, 0, 0) };

        _start.Text = "Start";
        _start.Size = new Size(110, 34);
        _start.Click += (_, _) => _ = RunActionAsync(ServiceAction.Start);

        _stop.Text = "Stop";
        _stop.Size = new Size(110, 34);
        _stop.Click += (_, _) => _ = RunActionAsync(ServiceAction.Stop);

        _restart.Text = "Restart";
        _restart.Size = new Size(110, 34);
        _restart.Font = new Font(Font, FontStyle.Bold);
        _restart.Click += (_, _) => _ = RunActionAsync(ServiceAction.Restart);

        _refresh.Text = "Refresh";
        _refresh.Size = new Size(100, 34);
        _refresh.Click += (_, _) => ReloadServices(initial: false);

        _cancel.Text = "Cancel";
        _cancel.Size = new Size(100, 34);
        _cancel.Enabled = false;
        _cancel.Click += (_, _) => { _cancel.Enabled = false; _status.Text = "Cancelling…"; _cts?.Cancel(); };

        flow.Controls.Add(_start);
        flow.Controls.Add(_stop);
        flow.Controls.Add(_restart);
        flow.Controls.Add(_refresh);
        flow.Controls.Add(_cancel);
        return flow;
    }

    /// <summary>
    /// AutoSize rather than a fixed width — "Select none" does not fit in the
    /// width that "Select all" needs, and a truncated caption is worse than an
    /// uneven row.
    /// </summary>
    private static Button MakeButton(string text, EventHandler onClick)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(92, 26),
            Padding = new Padding(8, 2, 8, 2),
            Margin = new Padding(0, 3, 6, 3)
        };
        b.Click += onClick;
        return b;
    }

    // -----------------------------------------------------------------------
    // Data
    // -----------------------------------------------------------------------
    private void ReloadServices(bool initial)
    {
        try
        {
            _services = ServiceInventory.Load(_includeDatabase.Checked);
        }
        catch (Exception ex)
        {
            AppendLog($"!! Could not enumerate services: {ex.Message}");
            return;
        }

        if (initial)
        {
            if (_services.Count == 0)
                AppendLog("No Veeam services found on this machine.");
            else
                AppendLog($"Found {_services.Count} Veeam service(s).");

            // Pre-check the core services — the common case is restarting those.
            foreach (var s in _services.Where(s => s.IsCore)) _checkedNames.Add(s.Name);
        }

        RebuildList();
    }

    /// <summary>Status-only update, applied in place so checkboxes and scroll position survive.</summary>
    private void RefreshStatuses()
    {
        if (_services.Count == 0) return;

        try { ServiceInventory.RefreshStatus(_services); }
        catch { return; }

        _list.BeginUpdate();
        try
        {
            foreach (ListViewItem item in _list.Items)
            {
                if (item.Tag is not VeeamServiceInfo info) continue;
                if (item.SubItems[2].Text != info.StatusText) item.SubItems[2].Text = info.StatusText;
                ApplyRowStyle(item, info);
            }
        }
        finally
        {
            _list.EndUpdate();
        }

        UpdateSummary();
    }

    private void RebuildList()
    {
        var text = _filter.Text.Trim();
        var statusChoice = _statusFilter.SelectedItem as string ?? "All";

        var visible = _services.Where(s =>
        {
            var matchesText = text.Length == 0 ||
                s.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                s.Name.Contains(text, StringComparison.OrdinalIgnoreCase);

            var matchesStatus = statusChoice switch
            {
                "Running" => s.IsRunning,
                "Stopped" => s.IsStopped,
                "Problems only" => s.IsUnexpectedlyStopped,
                _ => true
            };

            return matchesText && matchesStatus;
        });

        _suppressCheckEvents = true;
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var info in visible)
            {
                var item = new ListViewItem(new[]
                {
                    info.DisplayName,
                    info.Name,
                    info.StatusText,
                    info.StartModeText,
                    info.Account
                })
                {
                    Tag = info,
                    Checked = _checkedNames.Contains(info.Name)
                };

                ApplyRowStyle(item, info);
                _list.Items.Add(item);
            }
        }
        finally
        {
            _list.EndUpdate();
            _suppressCheckEvents = false;
        }

        UpdateSummary();
    }

    private void ApplyRowStyle(ListViewItem item, VeeamServiceInfo info)
    {
        // Red for automatic-but-stopped (the actual fault), grey for deliberately
        // stopped, green for running. Core services are bold.
        item.ForeColor = info switch
        {
            { IsUnexpectedlyStopped: true } => Color.Firebrick,
            { IsRunning: true } => Color.FromArgb(0, 110, 60),
            { IsTransitional: true } => Color.DarkOrange,
            _ => SystemColors.GrayText
        };

        var wantBold = info.IsCore;
        if (item.Font.Bold != wantBold)
            item.Font = new Font(_list.Font, wantBold ? FontStyle.Bold : FontStyle.Regular);
    }

    private void UpdateSummary()
    {
        var running = _services.Count(s => s.IsRunning);
        var problems = _services.Count(s => s.IsUnexpectedlyStopped);
        var selected = _checkedNames.Count;

        var text = $"{_services.Count} services · {running} running · {selected} selected";
        if (problems > 0)
        {
            text += $"  —  {problems} set to Automatic but stopped";
            _summary.ForeColor = Color.Firebrick;
        }
        else
        {
            _summary.ForeColor = SystemColors.GrayText;
        }

        _summary.Text = text;
    }

    private void SetAllChecked(bool value)
    {
        _suppressCheckEvents = true;
        try
        {
            foreach (ListViewItem item in _list.Items)
            {
                item.Checked = value;
                if (item.Tag is not VeeamServiceInfo info) continue;
                if (value) _checkedNames.Add(info.Name);
                else _checkedNames.Remove(info.Name);
            }
        }
        finally
        {
            _suppressCheckEvents = false;
        }
        UpdateSummary();
    }

    private void SelectCore()
    {
        _checkedNames.Clear();
        foreach (var s in _services.Where(s => s.IsCore)) _checkedNames.Add(s.Name);
        RebuildList();
    }

    private List<VeeamServiceInfo> CheckedServices() =>
        _services.Where(s => _checkedNames.Contains(s.Name)).ToList();

    // -----------------------------------------------------------------------
    // Actions
    // -----------------------------------------------------------------------
    private async Task RunActionAsync(ServiceAction action)
    {
        var selected = CheckedServices();
        if (selected.Count == 0)
        {
            _status.Text = "Nothing selected — tick the services you want to act on.";
            return;
        }

        SetBusy(true);
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var logProgress = new Progress<string>(AppendLog);

        try
        {
            _status.Text = "Working out dependency order…";
            var plan = await Task.Run(() => ServiceOrchestrator.BuildPlan(action, selected), token);

            JobGuardResult? guard = null;
            if (action != ServiceAction.Start)
            {
                _status.Text = "Checking for running backup jobs…";
                AppendLog("Checking for running backup jobs before touching services…");
                guard = await Task.Run(() => JobGuard.Check(token), token);
            }

            var actionOptions = new ServiceActionOptions
            {
                PerServiceTimeout = TimeSpan.FromSeconds((double)_stopTimeout.Value),
                ForceKillOnStopTimeout = _forceKill.Checked
            };

            if (!Confirm(action, plan, guard, actionOptions))
            {
                AppendLog($"{action} cancelled at the confirmation prompt.");
                _status.Text = "Cancelled.";
                return;
            }

            _status.Text = $"{action}…";
            AppendLog($"── {action}: {plan.OrderedServices.Count} service(s) in dependency order ──");

            var results = await Task.Run(
                () => ServiceOrchestrator.Execute(plan, actionOptions, logProgress, token), token);

            var ok = results.Count(r => r.Succeeded);
            var failed = results.Count - ok;
            var forced = results.Count(r => r.Forced && r.Succeeded);

            AppendLog($"{action} complete — {ok} succeeded, {failed} failed" +
                      (forced > 0 ? $", {forced} required a force kill." : "."));

            _status.Text = failed == 0
                ? $"{action} complete — all {ok} succeeded" + (forced > 0 ? $" ({forced} force-killed)." : ".")
                : $"{action} finished with {failed} failure(s) — see the activity log.";

            if (failed > 0)
            {
                var detail = string.Join(Environment.NewLine,
                    results.Where(r => !r.Succeeded).Select(r => $"{r.Name}: {r.Message}"));

                MessageBox.Show(this, detail, $"{action} — failures",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("Cancelled. Services may be part-way through the requested change.");
            _status.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            AppendLog($"!! {action} failed: {ex.Message}");
            _status.Text = $"{action} failed — see the activity log.";
            MessageBox.Show(this, ex.Message, $"{action} failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
            ReloadServices(initial: false);
        }
    }

    /// <summary>
    /// The safety gate. Shows exactly what will happen, including services the
    /// user did not select that must go down first, and any jobs in flight.
    /// </summary>
    private bool Confirm(
        ServiceAction action, ServicePlan plan, JobGuardResult? guard, ServiceActionOptions options)
    {
        var sb = new StringBuilder();
        var dangerous = guard is { ActivityDetected: true };

        if (dangerous)
        {
            sb.AppendLine("BACKUP ACTIVITY IS IN PROGRESS.");
            sb.AppendLine();
            sb.AppendLine(guard!.Describe());
            sb.AppendLine();
            sb.AppendLine($"Continuing will abort this work and may leave an incomplete restore point.");
            sb.AppendLine();
        }
        else if (guard is { Note: not null })
        {
            sb.AppendLine(guard.Note);
            sb.AppendLine();
        }

        sb.AppendLine($"{action} the following {plan.OrderedServices.Count} service(s), in this order:");
        sb.AppendLine();
        for (var i = 0; i < Math.Min(20, plan.OrderedServices.Count); i++)
            sb.AppendLine($"  {i + 1}. {plan.OrderedServices[i]}");
        if (plan.OrderedServices.Count > 20)
            sb.AppendLine($"  … and {plan.OrderedServices.Count - 20} more");

        if (plan.AdditionalDependents.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("These were NOT selected but depend on your selection, so they must stop too:");
            foreach (var name in plan.AdditionalDependents)
                sb.AppendLine($"  • {name}");
        }

        if (plan.DisabledServices.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("These have Start Type = Disabled and will fail to start:");
            foreach (var name in plan.DisabledServices)
                sb.AppendLine($"  • {name}");
        }

        if (options.ForceKillOnStopTimeout && action != ServiceAction.Start)
        {
            sb.AppendLine();
            sb.AppendLine($"FORCE KILL IS ARMED. Any service that has not stopped after " +
                          $"{options.PerServiceTimeout.TotalSeconds:0}s will have its host process terminated. " +
                          "The service gets no chance to flush state.");
        }

        sb.AppendLine();
        sb.Append("Continue?");

        var answer = MessageBox.Show(
            this,
            sb.ToString(),
            dangerous ? $"{action} — backup jobs are running" : $"Confirm {action}",
            MessageBoxButtons.YesNo,
            dangerous ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);   // default to No

        return answer == DialogResult.Yes;
    }

    private void SetBusy(bool busy)
    {
        _start.Enabled = _stop.Enabled = _restart.Enabled = _refresh.Enabled = !busy;
        _list.Enabled = !busy;
        _cancel.Enabled = busy;
        Cursor = busy ? Cursors.AppStarting : Cursors.Default;
    }

    private void AppendLog(string message)
    {
        if (InvokeRequired) { BeginInvoke(new Action<string>(AppendLog), message); return; }
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Stop(); _timer.Dispose(); }
        base.Dispose(disposing);
    }
}
