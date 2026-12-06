using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace AndroidVpnBridge;

internal sealed class DiagnosticsPage : UserControl
{
    private static readonly Color Ink = Color.FromArgb(27, 45, 62);
    private static readonly Color Muted = Color.FromArgb(79, 98, 113);
    private static readonly Color Background = Color.FromArgb(242, 246, 249);
    private readonly string siteFile;
    private readonly CancellationToken token;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private readonly ListView siteRows = new() { View = View.Details, FullRowSelect = true, MultiSelect = false,
        HideSelection = false, ShowItemToolTips = true, Dock = DockStyle.Fill, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    private readonly Button testSelected = ButtonWith("测试选中");
    private readonly Button testAll = ButtonWith("全部测试");
    private readonly Button addSite = ButtonWith("添加网址");
    private readonly Button removeSite = ButtonWith("移除");
    private readonly Button refreshIp = ButtonWith("查询出口");
    private readonly Button showIp = ButtonWith("显示 IP");
    private readonly Label ipDetails = new() { Dock = DockStyle.Fill, AutoEllipsis = true,
        UseMnemonic = false, Padding = new Padding(4, 7, 2, 2), ForeColor = Ink };
    private readonly Label scope = new() { AutoSize = true, ForeColor = Muted };
    private readonly TrafficChart chart = new() { Dock = DockStyle.Fill };
    private readonly Label[] meters = new Label[6];
    private int port;
    private bool ready;
    private bool testing;
    private bool queryingIp;
    private bool collecting;
    private bool revealIp;
    private ExitInfo? exit;
    private TrafficTotals? last;
    private long lastTime;

    internal DiagnosticsPage(BridgeProfile profile, CancellationToken token)
    {
        siteFile = profile.FilePath("diagnostic-sites.txt");
        this.token = token;
        Dock = DockStyle.Fill;
        BackColor = Background;
        AutoScroll = true;

        var layout = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 3,
            Padding = new Padding(14, 13, 14, 13), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 248));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 264));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var sites = Group("网站测试");
        var siteContent = Stack(2);
        siteContent.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        siteContent.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        siteContent.Controls.Add(Actions(testSelected, testAll, addSite, removeSite));
        siteRows.Columns.Add("网站", 140);
        siteRows.Columns.Add("耗时", 75);
        siteRows.Columns.Add("结果", 115);
        siteContent.Controls.Add(siteRows);
        sites.Controls.Add(siteContent);
        layout.Controls.Add(sites, 0, 0);

        var ip = Group("代理出口 IP");
        var ipContent = Stack(2);
        ipContent.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        ipContent.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        ipContent.Controls.Add(Actions(refreshIp, showIp));
        ipContent.Controls.Add(ipDetails);
        ip.Controls.Add(ipContent);
        layout.Controls.Add(ip, 1, 0);

        var traffic = Group("流量统计");
        var trafficContent = Stack(3);
        trafficContent.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        trafficContent.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        trafficContent.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
        var legend = Actions(
            new Label { Text = "上传", AutoSize = true, ForeColor = TrafficChart.UploadColor },
            new Label { Text = "下载", AutoSize = true, ForeColor = TrafficChart.DownloadColor },
            new Label { Text = "最近 10 分钟", AutoSize = true, ForeColor = Muted });
        trafficContent.Controls.Add(legend);
        trafficContent.Controls.Add(chart);
        string[] names = ["上传速度", "下载速度", "活跃连接", "已上传", "已下载", "代理进程内存"];
        var readings = new TableLayoutPanel { ColumnCount = 3, RowCount = 2, Dock = DockStyle.Fill,
            Padding = new Padding(0, 4, 0, 0) };
        for (int column = 0; column < 3; column++) readings.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
        for (int row = 0; row < 2; row++) readings.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        for (int index = 0; index < names.Length; index++)
        {
            var item = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, Dock = DockStyle.Fill,
                Margin = new Padding(2, 0, 5, 2), BackColor = Color.White };
            item.Controls.Add(new Label { Text = names[index], AutoSize = true, ForeColor = Muted }, 0, 0);
            meters[index] = new Label { Text = "—", AutoSize = true, ForeColor = Ink };
            item.Controls.Add(meters[index], 0, 1);
            readings.Controls.Add(item, index % 3, index / 3);
        }
        trafficContent.Controls.Add(readings);
        traffic.Controls.Add(trafficContent);
        layout.Controls.Add(traffic, 0, 1);
        layout.SetColumnSpan(traffic, 2);
        layout.Controls.Add(scope, 0, 2);
        layout.SetColumnSpan(scope, 2);

        LoadSites();
        Resize += (_, _) => ResizeColumns();
        siteRows.Resize += (_, _) => ResizeColumns();
        siteRows.SelectedIndexChanged += (_, _) => UpdateButtons();
        testSelected.Click += async (_, _) => await Test(siteRows.SelectedItems.Cast<ListViewItem>().ToArray());
        testAll.Click += async (_, _) => await Test(siteRows.Items.Cast<ListViewItem>().ToArray());
        addSite.Click += (_, _) => AddSite();
        removeSite.Click += (_, _) => RemoveSite();
        refreshIp.Click += async (_, _) => await RefreshExit();
        showIp.Click += (_, _) => { revealIp = !revealIp; RenderExit(); };
        timer.Tick += async (_, _) => await SampleTraffic();
        RenderExit();
        UpdateButtons();
        scope.Text = "流量仅统计经过安卓桥接的连接。";
        timer.Start();
    }

    private static GroupBox Group(string title) => new()
    {
        Text = title, Dock = DockStyle.Fill, ForeColor = Ink,
        Padding = new Padding(9), Margin = new Padding(3, 0, 6, 9)
    };

    private static TableLayoutPanel Stack(int rows) => new()
    {
        Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows
    };

    private static Button ButtonWith(string text) => new() { Text = text, AutoSize = true,
        MinimumSize = new Size(62, 28), Margin = new Padding(0, 0, 5, 4) };

    private static FlowLayoutPanel Actions(params Control[] items)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Top,
            Margin = new Padding(0, 1, 0, 3) };
        row.Controls.AddRange(items);
        return row;
    }

    private void ResizeColumns()
    {
        if (siteRows.ClientSize.Width < 100) return;
        siteRows.Columns[0].Width = Math.Max(75, siteRows.ClientSize.Width * 39 / 100);
        siteRows.Columns[1].Width = 70;
        siteRows.Columns[2].Width = Math.Max(72, siteRows.ClientSize.Width - siteRows.Columns[0].Width - 91);
    }

    internal void SetEndpoint(int value, bool connected)
    {
        bool changed = value != port || connected != ready;
        if (value != port)
        {
            last = null;
            chart.Reset();
            SetMeters();
        }
        if (value != port || (ready && !connected))
        {
            exit = null;
            revealIp = false;
            foreach (ListViewItem row in siteRows.Items) SetSite(row, "—", "未测试");
        }
        port = value;
        ready = connected;
        if (changed && !queryingIp) RenderExit();
        UpdateButtons();
    }

    private void LoadSites()
    {
        (string Name, string Address)[] defaults =
        [
            ("Apple", "https://www.apple.com/"),
            ("GitHub", "https://github.com/"),
            ("Google", "https://www.google.com/generate_204"),
            ("YouTube 网页", "https://www.youtube.com/generate_204"),
            ("YouTube 媒体域名", "https://redirector.googlevideo.com/report_mapping?di=no")
        ];
        foreach (var (name, address) in defaults) Insert(new WebsiteTarget(name, new Uri(address), false));
        Insert(new WebsiteTarget("视频分段测试", new Uri("https://media.w3.org/2010/05/sintel/trailer.mp4"), false, true));
        try
        {
            if (!File.Exists(siteFile)) return;
            foreach (string address in File.ReadLines(siteFile))
                if (WebsiteTarget.Parse(address) is Uri uri && !ContainsSite(uri))
                    Insert(new WebsiteTarget(uri.IdnHost, uri, true));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Insert(WebsiteTarget site) =>
        siteRows.Items.Add(new ListViewItem([site.Label, "—", "未测试"]) { Tag = site, ToolTipText = site.Address.AbsoluteUri });

    private bool ContainsSite(Uri uri) => siteRows.Items.Cast<ListViewItem>().Any(r => ((WebsiteTarget)r.Tag!).Address == uri);

    private void AddSite()
    {
        using var dialog = new Form { Text = "添加测试网址", FormBorderStyle = FormBorderStyle.FixedDialog,
            ClientSize = new Size(430, 112), StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, Font = Font };
        var input = new TextBox { Location = new Point(13, 15), Width = 402, PlaceholderText = "https://example.com" };
        var ok = ButtonWith("添加");
        ok.Location = new Point(341, 57);
        ok.DialogResult = DialogResult.OK;
        var cancel = ButtonWith("取消");
        cancel.Location = new Point(258, 57);
        cancel.DialogResult = DialogResult.Cancel;
        dialog.Controls.AddRange([input, ok, cancel]);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (WebsiteTarget.Parse(input.Text) is not Uri uri)
        {
            MessageBox.Show(this, "请输入有效的 HTTP 或 HTTPS 网址。", "网站测试");
            return;
        }
        if (ContainsSite(uri)) return;
        Insert(new WebsiteTarget(uri.IdnHost, uri, true));
        SaveSites();
    }

    private void RemoveSite()
    {
        if (siteRows.SelectedItems.Count != 1 || siteRows.SelectedItems[0].Tag is not WebsiteTarget { Custom: true })
            return;
        siteRows.Items.Remove(siteRows.SelectedItems[0]);
        SaveSites();
    }

    private void SaveSites()
    {
        try
        {
            File.WriteAllLines(siteFile, siteRows.Items.Cast<ListViewItem>()
                .Select(row => (WebsiteTarget)row.Tag!).Where(site => site.Custom).Select(site => site.Address.AbsoluteUri));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "无法保存测试网址。\n" + error.Message, "网站测试");
        }
    }

    private async Task Test(ListViewItem[] rows)
    {
        if (testing || !ready || rows.Length == 0) return;
        testing = true;
        int captured = port;
        UpdateButtons();
        try
        {
            using var http = BridgeDiagnostics.ProxiedClient(captured);
            const int concurrent = 4;
            for (int start = 0; start < rows.Length && !token.IsCancellationRequested && captured == port && ready; start += concurrent)
                await Task.WhenAll(rows.Skip(start).Take(concurrent).Select(row => TestOne(http, row, captured)));
        }
        finally
        {
            testing = false;
            if (!IsDisposed) UpdateButtons();
        }
    }

    private async Task TestOne(HttpClient client, ListViewItem row, int captured)
    {
        SetSite(row, "—", "测试中…");
        try
        {
            var (time, code, bytes) = await BridgeDiagnostics.TestWebsite(client, (WebsiteTarget)row.Tag!, token);
            if (captured == port && ready && !token.IsCancellationRequested)
                SetSite(row, $"{time.TotalMilliseconds:F0} ms", bytes > 0
                    ? $"{code} · {TrafficChart.SizeText(bytes)}" : $"HTTP {code}");
        }
        catch (OperationCanceledException)
        {
            if (captured == port && ready && !token.IsCancellationRequested) SetSite(row, "—", "请求超时");
        }
        catch (HttpRequestException error)
        {
            if (captured != port || !ready || token.IsCancellationRequested) return;
            string result = error.HttpRequestError switch
            {
                HttpRequestError.ProxyTunnelError => "代理连接失败",
                HttpRequestError.SecureConnectionError => "TLS 连接失败",
                _ => "请求失败"
            };
            SetSite(row, "—", result);
        }
    }

    private static void SetSite(ListViewItem row, string elapsed, string status)
    {
        row.SubItems[1].Text = elapsed;
        row.SubItems[2].Text = status;
    }

    private async Task RefreshExit()
    {
        if (queryingIp || !ready) return;
        queryingIp = true;
        int captured = port;
        UpdateButtons();
        ipDetails.Text = "正在通过安卓代理查询出口…";
        try
        {
            var result = await BridgeDiagnostics.ReadExit(captured, token);
            if (captured == port && ready && !token.IsCancellationRequested)
            {
                exit = result;
                RenderExit();
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested && captured == port && ready)
                ipDetails.Text = "出口查询暂未成功。可稍后重试。";
        }
        finally
        {
            queryingIp = false;
            if (!IsDisposed) UpdateButtons();
        }
    }

    private void RenderExit()
    {
        if (exit == null)
        {
            ipDetails.Text = ready ? "点「查询出口」查看代理使用的公网 IP。" : "连接安卓 VPN 后可查询代理出口。";
            return;
        }
        string location = string.Join("，", new[] { exit.Country, exit.Region, exit.City }
            .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
        string address = revealIp ? exit.Address : "••••••••••";
        ipDetails.Text = $"IP 地址    {address}\n" +
            $"位置        {Known(location)}\n" +
            $"网络组织  {Known(exit.Organization)}\n" +
            $"自治域    {Known(exit.Asn)}\n" +
            $"时区        {Known(exit.TimeZone)}\n" +
            $"来源        {exit.Source}";
        showIp.Text = revealIp ? "隐藏 IP" : "显示 IP";
    }

    private static string Known(string text) => text.Length == 0 ? "—" : text;

    private void UpdateButtons()
    {
        testSelected.Enabled = ready && !testing && siteRows.SelectedItems.Count > 0;
        testAll.Enabled = ready && !testing && siteRows.Items.Count > 0;
        addSite.Enabled = !testing;
        removeSite.Enabled = !testing && siteRows.SelectedItems.Count == 1
            && siteRows.SelectedItems[0].Tag is WebsiteTarget { Custom: true };
        refreshIp.Enabled = ready && !queryingIp;
        showIp.Enabled = exit != null && !queryingIp;
    }

    private async Task SampleTraffic()
    {
        if (collecting || port == 0 || token.IsCancellationRequested) return;
        collecting = true;
        int captured = port;
        try
        {
            TrafficTotals sample = await BridgeDiagnostics.ReadTraffic(captured, token);
            if (captured != port || IsDisposed || token.IsCancellationRequested) return;
            long now = Stopwatch.GetTimestamp();
            double upload = 0, download = 0;
            if (last != null && last.Session == sample.Session)
            {
                double seconds = Stopwatch.GetElapsedTime(lastTime, now).TotalSeconds;
                if (seconds > 0)
                {
                    upload = Math.Max(0, sample.Upload - last.Upload) / seconds;
                    download = Math.Max(0, sample.Download - last.Download) / seconds;
                }
            }
            else chart.Reset();
            last = sample;
            lastTime = now;
            chart.Add(upload, download);
            SetMeters(TrafficChart.SizeText(upload) + "/s", TrafficChart.SizeText(download) + "/s",
                sample.Connections.ToString(), TrafficChart.SizeText(sample.Upload),
                TrafficChart.SizeText(sample.Download), sample.MemoryKiB > 0 ? TrafficChart.SizeText(sample.MemoryKiB * 1024d) : "—");
            scope.Text = "仅统计安卓桥接流量。代理进程重启后累计值重新计数。";
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            if (captured == port && !IsDisposed && !token.IsCancellationRequested)
            {
                scope.Text = "暂未收到安卓桥接的流量数据。";
                SetMeters();
            }
        }
        finally { collecting = false; }
    }

    private void SetMeters(params string[] values)
    {
        for (int index = 0; index < meters.Length; index++)
            meters[index].Text = index < values.Length ? values[index] : "—";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}
