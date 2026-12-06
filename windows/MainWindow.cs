namespace AndroidVpnBridge;

internal sealed class MainWindow : Form
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly BridgeProfile profile;
    private readonly System.Windows.Forms.Timer monitor = new() { Interval = 1800 };
    private readonly Label status = new();
    private readonly Button startup = new() { Text = "安装并启动模拟器" };
    private readonly Button openData = new() { Text = "打开下载目录" };
    private readonly Button install = new() { Text = "安装 VPN APK" };
    private readonly Button importApps = new() { Text = "同步默认应用" };
    private readonly Button playStore = new() { Text = "打开 Google Play" };
    private readonly Button vpnSettings = new() { Text = "安卓 VPN 设置" };
    private readonly Button refresh = new() { Text = "刷新列表" };
    private readonly Button openApp = new() { Text = "打开 VPN" };
    private readonly Button switchProxy = new() { Text = "接入 Windows 代理" };
    private readonly ComboBox vpnApps = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox windowsApps = new() { DropDownStyle = ComboBoxStyle.DropDownList,
        DisplayMember = nameof(ProxyApplication.Label) };
    private readonly Label appProxyHint = new() { AutoSize = true };
    private readonly Button pickWindowsApp = new() { Text = "选择应用…" };
    private readonly Button launchWindowsApp = new() { Text = "用安卓代理打开" };
    private readonly DiagnosticsPage diagnostics;
    private AndroidRuntime? runtime;
    private ProxyGuard? guard;
    private Task? command;
    private Task? poll;
    private bool started;
    private bool closing;
    private bool closeApproved;
    private bool? available;
    private string importedAppsStatus = "";
    internal bool IsClosing => closing;
    private string ChosenApp => profile.FilePath("vpn-app.txt");
    private string ChosenWindowsApp => profile.FilePath("windows-app.txt");

    internal MainWindow(BridgeProfile profile, Action<IWin32Window> chooseProfile)
    {
        this.profile = profile;
        Text = $"Android VPN Bridge {Application.ProductVersion} · {profile.Name}";
        if (Environment.ProcessPath is string executable)
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(executable);
        Font = new Font("Microsoft YaHei UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(690, 505);
        ClientSize = new Size(830, 660);
        BackColor = Color.FromArgb(245, 248, 251);
        ForeColor = Color.FromArgb(27, 45, 62);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(26, 20, 26, 20),
            ColumnCount = 1, RowCount = 9 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (int row = 0; row < 5; row++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var bridgeTab = new TabPage("桥接") { BackColor = BackColor };
        bridgeTab.Controls.Add(layout);
        diagnostics = new DiagnosticsPage(profile, lifetime.Token);
        var diagnosticTab = new TabPage("诊断与流量");
        diagnosticTab.Controls.Add(diagnostics);
        tabs.TabPages.AddRange([bridgeTab, diagnosticTab]);
        Controls.Add(tabs);

        layout.Controls.Add(new Label { Text = "安卓 VPN 桥接", AutoSize = true,
            Font = new Font(Font.FontFamily, 21, FontStyle.Bold), Margin = new Padding(0, 0, 0, 4) });
        layout.Controls.Add(new Label { Text = "通过安卓 VPN 为选定的 Windows 应用提供 HTTP 代理。",
            AutoSize = true, Margin = new Padding(0, 0, 0, 12) });
        var otherProfile = new Button { Text = "打开其他配置…" };
        otherProfile.Click += (_, _) => { if (!closing) chooseProfile(this); };
        var profileName = new Label { Text = $"当前配置　{profile.Name}", AutoSize = true,
            Margin = new Padding(0, 8, 14, 0) };
        layout.Controls.Add(Row(profileName, otherProfile));
        status.Dock = DockStyle.Fill;
        status.BackColor = Color.White;
        status.Padding = new Padding(13);
        status.Margin = new Padding(0, 0, 0, 13);
        layout.Controls.Add(status);
        layout.Controls.Add(profile.IsDefault
            ? Row(startup, install, playStore, vpnSettings)
            : Row(startup, install, playStore, vpnSettings, importApps));
        var selector = Row(vpnApps, refresh, openApp);
        vpnApps.Width = 268;
        vpnApps.Margin = new Padding(0, 5, 8, 6);
        layout.Controls.Add(selector);
        layout.Controls.Add(CreateAppProxySection());
        layout.Controls.Add(profile.IsDefault ? Row(switchProxy, openData) : Row(openData));
        layout.Controls.Add(new Label { Text = "关闭此配置窗口会断开使用该配置的应用。",
            AutoSize = true, Margin = new Padding(0, 6, 0, 0) });

        startup.Click += (_, _) => Launch(Start);
        openData.Click += (_, _) => OpenDownloadFolder();
        install.Click += (_, _) => InstallApk();
        importApps.Click += (_, _) => Launch(async token =>
        {
            await ImportApps(token);
            await RefreshApps(token);
            await Poll();
        });
        playStore.Click += (_, _) => Launch(token => runtime!.OpenStore(token));
        vpnSettings.Click += (_, _) => Launch(token => runtime!.OpenVpnSettings(token));
        refresh.Click += (_, _) => Launch(RefreshApps);
        openApp.Click += (_, _) => Launch(OpenSelectedApp);
        vpnApps.SelectedIndexChanged += (_, _) => UpdateControls();
        switchProxy.Click += (_, _) => Launch(ToggleProxy);
        pickWindowsApp.Click += (_, _) => ChooseWindowsApp();
        launchWindowsApp.Click += (_, _) => Launch(OpenWindowsApp);
        windowsApps.SelectedIndexChanged += (_, _) => UpdateControls();
        windowsApps.DropDown += (_, _) => RefreshWindowsApps((windowsApps.SelectedItem as ProxyApplication)?.Executable);
        RefreshWindowsApps(File.Exists(ChosenWindowsApp) ? File.ReadAllText(ChosenWindowsApp) : null);
        monitor.Tick += (_, _) =>
        {
            if (!closing && started && command is not { IsCompleted: false } && poll is not { IsCompleted: false })
                poll = Poll();
        };
        FormClosing += CloseWindow;
        Shown += (_, _) => { if (AndroidRuntime.SdkReady) Launch(Start); };

        status.Text = AndroidRuntime.SdkReady
            ? "准备启动安卓模拟器…"
            : "尚未开始下载。点击“安装并启动模拟器”开始，约需下载 2.5 GB。\n下载进度会显示在这里。";
        UpdateControls();
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, 5) };
        foreach (Control control in controls)
        {
            if (control is Button button)
            {
                button.AutoSize = true;
                button.MinimumSize = new Size(105, 35);
                button.Margin = new Padding(0, 0, 8, 0);
            }
            panel.Controls.Add(control);
        }
        return panel;
    }

    private GroupBox CreateAppProxySection()
    {
        var group = new GroupBox { Text = "按应用使用代理", Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10, 8, 10, 8) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 1, RowCount = 2,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0) };
        windowsApps.Width = 230;
        windowsApps.Margin = new Padding(0, 5, 8, 0);
        layout.Controls.Add(Row(windowsApps, pickWindowsApp, launchWindowsApp));
        appProxyHint.Margin = new Padding(0, 0, 0, 3);
        layout.Controls.Add(appProxyHint);
        group.Controls.Add(layout);
        return group;
    }

    private void RefreshWindowsApps(string? selection = null)
    {
        windowsApps.Items.Clear();
        ProxyApplication[] apps = ProxyApplications.Load();
        windowsApps.Items.AddRange(apps);
        if (apps.Length == 0) return;
        int index = Array.FindIndex(apps, app => string.Equals(app.Executable, selection,
            StringComparison.OrdinalIgnoreCase));
        windowsApps.SelectedIndex = Math.Max(index, 0);
    }

    private void ChooseWindowsApp()
    {
        using var picker = new OpenFileDialog { Title = "选择要使用安卓代理的 Windows 应用",
            Filter = "Windows 应用 (*.exe)|*.exe", CheckFileExists = true, RestoreDirectory = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        string executable = picker.FileName;
        Launch(_ =>
        {
            ProxyApplications.Add(executable);
            RefreshWindowsApps(executable);
            return Task.CompletedTask;
        });
    }

    private async Task OpenWindowsApp(CancellationToken token)
    {
        if (windowsApps.SelectedItem is not ProxyApplication app) return;
        available = await runtime!.CheckProxy(token);
        if (available != true) throw new IOException("请先在模拟器里连接 VPN，再打开 Windows 应用。");

        string selectedExecutable = app.Executable;
        app = await app.ResolveForLaunch(token);
        if (app.UsesChromiumProxy)
            ReportStartup($"正在通过安卓代理启动 {app.Label}…{Environment.NewLine}{app.Executable}");
        using var process = System.Diagnostics.Process.Start(app.CreateStartInfo(runtime.ProxyPort, profile))
            ?? throw new IOException("无法打开 " + app.Label);
        if (app.UsesChromiumProxy)
            await CheckDesktopLaunch(process, app.Label, token);
        File.WriteAllText(ChosenWindowsApp, selectedExecutable);
    }

    private async Task CheckDesktopLaunch(System.Diagnostics.Process process, string label, CancellationToken token)
    {
        using var firstSeconds = CancellationTokenSource.CreateLinkedTokenSource(token);
        firstSeconds.CancelAfter(TimeSpan.FromSeconds(2));
        try { await process.WaitForExitAsync(firstSeconds.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }
        string message = $"{label} 启动后立即退出（代码 {process.ExitCode}）。请检查任务栏和托盘，完全退出已有实例后重试。";
        ReportStartup(message);
        throw new IOException(message);
    }

    private void Launch(Func<CancellationToken, Task> action)
    {
        if (closing || command is { IsCompleted: false }) return;
        monitor.Stop();
        command = Run(action);
    }

    private async Task Run(Func<CancellationToken, Task> action)
    {
        SetBusy(true);
        try
        {
            if (poll != null) await poll;
            await action(lifetime.Token);
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception error)
        {
            if (!closing)
            {
                status.Text = error.Message;
                MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else System.Diagnostics.Trace.TraceWarning(error.Message);
        }
        finally
        {
            SetBusy(false);
            if (!closing && started) monitor.Start();
        }
    }

    private async Task Start(CancellationToken token)
    {
        if (runtime is not null) await runtime.DisposeAsync();
        started = false;
        available = null;
        runtime = new AndroidRuntime(profile);
        try
        {
            await runtime.Start(ReportStartup, token);
        }
        catch (Exception error)
        {
            if (!closing) ReportStartup(error.Message);
            await runtime.DisposeAsync();
            runtime = null;
            throw;
        }
        started = true;
        if (!profile.IsDefault) await ImportApps(token);
        await RefreshApps(token);
        if (vpnApps.SelectedItem is string && await runtime.CheckProxy(token) != true)
            await OpenSelectedApp(token);
        await Poll();
    }

    private void OpenDownloadFolder()
    {
        try
        {
            using var explorer = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = profile.Home,
                UseShellExecute = true
            });
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            MessageBox.Show(this, profile.Home + Environment.NewLine + error.Message, Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ReportStartup(string message)
    {
        if (!closing) status.Text = message;
        try
        {
            File.AppendAllText(profile.FilePath("setup.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task RefreshApps(CancellationToken token)
    {
        string? selected = vpnApps.SelectedItem as string ?? (File.Exists(ChosenApp) ? File.ReadAllText(ChosenApp) : null);
        string[] installed = await runtime!.GetVpnApps(token);
        vpnApps.Items.Clear();
        vpnApps.Items.AddRange(installed.Cast<object>().ToArray());
        if (selected != null && installed.Contains(selected)) vpnApps.SelectedItem = selected;
        else if (installed.Length == 1) vpnApps.SelectedIndex = 0;
    }

    private async Task OpenSelectedApp(CancellationToken token)
    {
        if (vpnApps.SelectedItem is not string name) return;
        await runtime!.OpenVpnApp(name, token);
        File.WriteAllText(ChosenApp, name);
    }

    private void InstallApk()
    {
        using var picker = new OpenFileDialog { Filter = "Android APK (*.apk)|*.apk", CheckFileExists = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        string file = picker.FileName;
        Launch(async token =>
        {
            status.Text = "正在安装 VPN APK…";
            await runtime!.Install(file, token);
            await RefreshApps(token);
            await Poll();
        });
    }

    private async Task ImportApps(CancellationToken token)
    {
        try
        {
            importedAppsStatus = await runtime!.ImportDefaultApps(ReportStartup, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            importedAppsStatus = "同步默认应用失败：" + error.Message;
        }

        ReportStartup(importedAppsStatus);
    }

    private async Task ToggleProxy(CancellationToken token)
    {
        if (guard != null)
        {
            await Restore();
        }
        else
        {
            available = await runtime!.CheckProxy(token);
            if (available != true)
                throw new IOException("请先在模拟器里连接 VPN，再接入 Windows 代理。");
            await Connect(token);
        }
        UpdateStatus();
    }

    private async Task Connect(CancellationToken token)
    {
        int port = runtime!.ProxyPort;
        guard = await Task.Run(() => ProxyGuard.Start(port, token), token);
    }

    private async Task Restore()
    {
        if (guard == null) return;
        ProxyGuard session = guard;
        guard = null;
        await Task.Run(async () => await session.DisposeAsync());
    }

    private async Task Poll()
    {
        if (closing || !started) return;
        try
        {
            available = await runtime!.CheckProxy(lifetime.Token);
            if (!closing) UpdateStatus();
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception error) { if (!closing) status.Text = error.Message; }
        UpdateControls();
    }

    private void UpdateStatus()
    {
        if (guard != null && !ProxyGuard.UsesPort(runtime!.ProxyPort))
        {
            status.Text = "Windows 系统代理已被其他程序更改。你仍可按应用使用安卓代理。";
            return;
        }

        string vpnStatus = (guard != null, available) switch
        {
            (true, true) => $"Windows 系统代理已接入安卓 VPN。\n本机地址 127.0.0.1:{runtime!.ProxyPort}",
            (true, _) => "安卓 VPN 已断开。可重连，或点“恢复 Windows 网络”。",
            (false, true) => $"安卓 VPN 已连接，可按应用打开独立窗口。\n本机地址 127.0.0.1:{runtime!.ProxyPort}",
            (false, false) => "请先在模拟器里连接 VPN。",
            _ => "安卓转发组件暂未响应。请检查模拟器是否仍在运行。"
        };
        status.Text = profile.IsDefault ? vpnStatus : vpnStatus + "\n\n" + importedAppsStatus;
    }

    private void SetBusy(bool value)
    {
        UseWaitCursor = value;
        UpdateControls();
    }

    private void UpdateControls()
    {
        diagnostics.SetEndpoint(runtime?.ProxyPort ?? 0, available == true && !closing);
        bool idle = !UseWaitCursor && !closing;
        startup.Visible = !started;
        startup.Text = AndroidRuntime.SdkReady ? "启动模拟器" : "安装并启动模拟器";
        startup.Enabled = idle && !started;
        install.Enabled = playStore.Enabled = vpnSettings.Enabled = refresh.Enabled = vpnApps.Enabled = idle && started;
        importApps.Enabled = idle && started;
        openApp.Enabled = idle && started && vpnApps.SelectedItem is string;
        switchProxy.Enabled = idle && started && (guard != null || available == true);
        switchProxy.Text = guard == null ? "接入 Windows 代理" : "恢复 Windows 网络";
        pickWindowsApp.Enabled = idle;
        windowsApps.Enabled = idle;
        launchWindowsApp.Enabled = idle && started && available == true && windowsApps.SelectedItem is ProxyApplication;
        appProxyHint.Text = windowsApps.SelectedItem switch
        {
            ProxyApplication { HasSeparateBrowserProfile: true } => "使用独立浏览器窗口，Windows 系统代理照旧。",
            ProxyApplication { IsChatGptDesktop: true } => "代理应用于桌面界面和 Codex 后台。请先退出桌面端再打开。",
            ProxyApplication { UsesChromiumProxy: true } => "请先完全退出已有实例，再用此配置打开。",
            ProxyApplication { RunsInTerminal: true } => "在独立终端启动 Codex，退出时会保留终端和报错信息。",
            ProxyApplication => "仅适用于支持 HTTP_PROXY / HTTPS_PROXY 的应用，使用前请关闭原实例。",
            _ => "选择一个浏览器或支持 HTTP 代理变量的 Windows 应用。"
        };
    }

    private async void CloseWindow(object? sender, FormClosingEventArgs e)
    {
        if (closeApproved) return;
        if (e.CloseReason == CloseReason.WindowsShutDown)
        {
            lifetime.Cancel();
            try { guard?.ReleaseForShutdown(); }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning(error.Message); }
            return;
        }
        e.Cancel = true;
        if (closing) return;
        closing = true;
        monitor.Stop();
        status.Text = guard != null ? "正在恢复 Windows 代理并关闭模拟器…" : "正在关闭此配置的模拟器…";
        UpdateControls();
        if (guard == null) Hide();

        // Return to the window message loop before cancellation and native process cleanup.
        await Task.Yield();
        try
        {
            await Task.WhenAll(lifetime.CancelAsync(), command ?? Task.CompletedTask, poll ?? Task.CompletedTask);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning(error.Message);
        }

        try
        {
            await Restore();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "恢复 Windows 代理", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            try { if (runtime != null) await runtime.DisposeAsync(); }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "关闭安卓模拟器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            monitor.Dispose();
            lifetime.Dispose();
            closeApproved = true;
            if (!IsDisposed) Close();
        }
    }
}
