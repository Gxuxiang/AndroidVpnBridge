namespace AndroidVpnBridge;

internal sealed class BridgeWindows : ApplicationContext
{
    private readonly Dictionary<string, MainWindow> windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> reopenAfterClose = new(StringComparer.OrdinalIgnoreCase);

    internal BridgeWindows() => Open(BridgeProfile.Default);

    private void Open(BridgeProfile profile)
    {
        if (windows.TryGetValue(profile.AvdName, out var existing))
        {
            if (existing.IsClosing)
            {
                reopenAfterClose.Add(profile.AvdName);
                if (!existing.Visible) existing.Show();
            }
            if (existing.WindowState == FormWindowState.Minimized) existing.WindowState = FormWindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new MainWindow(profile, Choose);
        windows.Add(profile.AvdName, window);
        window.FormClosed += (_, _) =>
        {
            windows.Remove(profile.AvdName);
            if (reopenAfterClose.Remove(profile.AvdName)) Open(profile);
            if (windows.Count == 0) ExitThread();
        };
        window.Show();
    }

    private void Choose(IWin32Window owner)
    {
        using var dialog = new Form
        {
            Text = "打开其他 VPN 配置", StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            ShowInTaskbar = false, Font = new Font("Microsoft YaHei UI", 10), ClientSize = new Size(410, 150)
        };
        var name = new ComboBox { Dock = DockStyle.Top, MaxLength = 30 };
        name.Items.AddRange(BridgeProfile.Names());
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 43 };
        var open = new Button { Text = "打开配置", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(open);
        buttons.Controls.Add(cancel);
        dialog.Padding = new Padding(14);
        dialog.Controls.Add(buttons);
        dialog.Controls.Add(name);
        dialog.Controls.Add(new Label { Text = "选择已有配置，或输入新名称", Dock = DockStyle.Top, Height = 28 });
        dialog.AcceptButton = open;
        dialog.CancelButton = cancel;
        dialog.ActiveControl = name;
        while (dialog.ShowDialog(owner) == DialogResult.OK)
        {
            try
            {
                Open(BridgeProfile.Open(name.Text));
                return;
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(owner, error.Message, dialog.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
