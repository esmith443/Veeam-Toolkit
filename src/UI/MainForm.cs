namespace VeeamDiagCollector.UI;

/// <summary>
/// Shell window. Owns the tabs and the "something is still running" guard on close.
/// </summary>
public sealed class MainForm : Form
{
    private readonly CollectPanel _collect = new();
    private readonly ServicesPanel _services = new();

    public MainForm()
    {
        Text = "Veeam Toolkit";
        Font = new Font("Segoe UI", 9F);
        StartPosition = FormStartPosition.CenterScreen;

        // Fonts scale with DPI but raw pixel sizes do not, so a window fixed at
        // 940x820 is cramped on a 125% display and clips its own controls.
        // LogicalToDeviceUnits keeps the window proportional to its content.
        MinimumSize = LogicalToDeviceUnits(new Size(820, 700));
        Size = LogicalToDeviceUnits(new Size(940, 820));

        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(14, 6) };

        var servicesTab = new TabPage("Services") { UseVisualStyleBackColor = true };
        servicesTab.Controls.Add(_services);

        var collectTab = new TabPage("Collect Diagnostics") { UseVisualStyleBackColor = true };
        collectTab.Controls.Add(_collect);

        // Services first: it is the thing people open the tool for day to day.
        tabs.TabPages.Add(servicesTab);
        tabs.TabPages.Add(collectTab);

        Controls.Add(tabs);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        var busy = _collect.IsBusy
            ? "A diagnostic collection is still running."
            : _services.IsBusy
                ? "A service operation is still running."
                : null;

        if (busy is not null)
        {
            var answer = MessageBox.Show(this,
                $"{busy}\n\nCancel it and close?",
                "Operation in progress", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

            if (answer != DialogResult.Yes) { e.Cancel = true; return; }

            _collect.RequestCancel();
            _services.RequestCancel();
        }

        base.OnFormClosing(e);
    }
}
