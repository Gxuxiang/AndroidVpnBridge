using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AndroidVpnBridge;

internal sealed partial class AndroidRuntime(BridgeProfile profile) : IAsyncDisposable
{
    private const string Agent = "local.androidvpnbridge.agent";
    private const string Image = "system-images;android-35;google_apis_playstore;x86_64";
    private const string ToolsUrl =
        "https://dl.google.com/android/repository/commandlinetools-win-15859902_latest.zip";
    private const string ToolsDigest = "90ae805d20434428bffcb699c290860f19bb5f66a67e6b330067e3de801fb04a";
    private const string JdkUrl =
        "https://download.visualstudio.microsoft.com/download/pr/8655481c-e073-4a0f-9299-24a100f77097/b06c72832c1cb5c16bd85a1fba2c309d/microsoft-jdk-21.0.13.1-windows-x64.zip";
    private const string JdkDigest = "206e1fff36e6651cf3317901f185b66e755b4a4cbac916260b3595444deb5452";
    private static readonly string Sdk = Paths.File("sdk");
    private static readonly SemaphoreSlim SetupGate = new(1);
    private static readonly SemaphoreSlim ForwardGate = new(1);
    private static readonly HashSet<int> ConsolePorts = [];
    private string Avd => profile.AvdName;
    private string AvdHome => profile.FilePath("avd");
    private string UserHome => profile.FilePath("android");
    private string Temp => profile.FilePath("temp");
    private static string Cli => Path.Combine(Sdk, "cmdline-tools", "bridge");
    private static string Emulator => Path.Combine(Sdk, "emulator", "emulator.exe");
    private static string Adb => Path.Combine(Sdk, "platform-tools", "adb.exe");
    private string AvdDescriptor => Path.Combine(AvdHome, Avd + ".ini");

    private bool HasAvd
    {
        get
        {
            if (!File.Exists(AvdDescriptor)) return false;
            string? entry = File.ReadLines(AvdDescriptor).FirstOrDefault(line => line.StartsWith("path=", StringComparison.Ordinal));
            if (entry == null) return false;
            string directory = entry["path=".Length..];
            return Path.IsPathFullyQualified(directory) && File.Exists(Path.Combine(directory, "config.ini"));
        }
    }
    private static string ImageBinary => Path.Combine(Sdk, "system-images", "android-35",
        "google_apis_playstore", "x86_64", "system.img");
    private static string? Java => Directory.Exists(Paths.File("jdk"))
        ? Directory.EnumerateDirectories(Paths.File("jdk")).Select(dir => Path.Combine(dir, "bin", "java.exe"))
            .FirstOrDefault(File.Exists)
        : null;
    internal static bool SdkReady => File.Exists(Emulator) && File.Exists(Adb) && File.Exists(ImageBinary);

    private Process? emulator;
    private EmulatorLog? emulatorLog;
    private string? serial;
    private int consolePort;
    internal int ProxyPort { get; private set; }

    internal async Task Start(Action<string> progress, CancellationToken token)
    {
        Directory.CreateDirectory(UserHome);
        Directory.CreateDirectory(Temp);
        if (!SdkReady || !HasAvd)
        {
            await SetupGate.WaitAsync(token);
            try { if (!SdkReady || !HasAvd) await SetUp(progress, token); }
            finally { SetupGate.Release(); }
        }

        using var boot = CancellationTokenSource.CreateLinkedTokenSource(token);
        boot.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            progress("正在启动安卓模拟器…");
            await EnsureEmulator(boot.Token);
            var elapsed = Stopwatch.StartNew();
            int lastUpdate = -1;
            while (await BootState(boot.Token) != "1")
            {
                if (emulatorLog?.Failure is string failure)
                    throw new IOException("安卓模拟器启动失败。\n" + failure);
                if (emulator?.HasExited == true)
                    throw new IOException("模拟器已退出。打开下载目录可查看 emulator.log。");

                int interval = (int)elapsed.Elapsed.TotalSeconds / 10;
                if (interval != lastUpdate)
                {
                    lastUpdate = interval;
                    progress($"正在等待安卓系统开机（{(int)elapsed.Elapsed.TotalSeconds} 秒）…");
                }
                await Task.Delay(1250, boot.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("安卓启动超时。请检查模拟器窗口和 emulator.log。");
        }

        progress("正在安装安卓转发组件…");
        string agentPath = profile.FilePath("agent.apk");
        await using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("AndroidVpnBridge.agent.apk")
            ?? throw new IOException("EXE 缺少安卓转发组件。"))
        await using (var file = File.Create(agentPath))
            await resource.CopyToAsync(file, token);
        await Install(agentPath, token);

        await Device(["shell", "am", "start", "-n", Agent + "/.StartActivity"], token);
        ProxyPort = await StartForward(token);
        using var health = CancellationTokenSource.CreateLinkedTokenSource(token);
        health.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            while (await CheckProxy(health.Token) is null) await Task.Delay(500, health.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("模拟器内的代理服务没有响应。请解锁模拟器后重试。");
        }
    }

    private async Task<int> StartForward(CancellationToken token)
    {
        await ForwardGate.WaitAsync(token);
        try { return await AllocateForward(token); }
        finally { ForwardGate.Release(); }
    }

    private async Task<int> AllocateForward(CancellationToken token)
    {
        const string guestPort = "tcp:28180";
        string portFile = profile.ProxyPortFile;
        HashSet<int> reserved = profile.OtherProxyPorts();
        if (File.Exists(portFile) && int.TryParse(File.ReadAllText(portFile), out int saved) &&
            saved is >= 1024 and <= 65535 && !reserved.Contains(saved))
        {
            string requested = $"tcp:{saved}";
            string rules = await Device(["forward", "--list"], token);
            bool alreadyMapped = rules.Split('\n').Any(line =>
                line.Trim().Equals($"{serial} {requested} {guestPort}", StringComparison.Ordinal));
            if (alreadyMapped) return saved;
            try
            {
                await Device(["forward", "--no-rebind", requested, guestPort], token);
                return saved;
            }
            catch (IOException)
            {
                // An occupied port must keep its original mapping.
            }
        }

        const int firstPort = 53000;
        const int portCount = 2000;
        foreach (var listener in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
            reserved.Add(listener.Port);
        int offset = Random.Shared.Next(portCount);
        var candidates = Enumerable.Range(0, portCount)
            .Select(index => firstPort + (offset + index) % portCount)
            .Where(port => !reserved.Contains(port)).Take(16);
        foreach (int chosen in candidates)
        {
            try { await Device(["forward", "--no-rebind", $"tcp:{chosen}", guestPort], token); }
            catch (IOException) { continue; }

            // Make the mapping visible to shutdown even if saving the port fails.
            ProxyPort = chosen;
            File.WriteAllText(portFile, chosen.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return chosen;
        }
        throw new IOException("无法为此配置分配独立的本机代理端口。");
    }

    private async Task<string?> FindEmulator(string avd, CancellationToken token)
    {
        string connected = await RunAdb(["devices"], token);
        foreach (var line in connected.Split('\n'))
        {
            var match = Regex.Match(line, @"^(emulator-\d+)\s+device\b");
            if (!match.Success) continue;
            string existing = match.Groups[1].Value;
            string description;
            try { description = await RunAdb(["-s", existing, "emu", "avd", "name"], token); }
            catch (IOException) { continue; }
            if (description.Split('\n', StringSplitOptions.TrimEntries).Contains(avd)) return existing;
        }
        return null;
    }

    private async Task EnsureEmulator(CancellationToken token)
    {
        serial = await FindEmulator(Avd, token);
        if (serial != null) return;

        string acceleration = await ChildProcess.Run(Configure(Emulator, ["-accel-check"]), token);
        string[] report = acceleration.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        int startOfReport = Array.IndexOf(report, "accel:");
        if (startOfReport >= 0 && startOfReport + 1 < report.Length && report[startOfReport + 1] != "0")
            throw new IOException("安卓模拟器无法使用硬件虚拟化。请在 Windows 功能中启用 Windows 虚拟机监控程序平台。\n" + acceleration);

        lock (ConsolePorts)
        {
            var endpoints = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Select(item => item.Port).ToHashSet();
            consolePort = Enumerable.Range(0, 16).Select(index => 5554 + index * 2)
                .FirstOrDefault(port => !ConsolePorts.Contains(port) &&
                    !endpoints.Contains(port) && !endpoints.Contains(port + 1));
            if (consolePort == 0) throw new IOException("模拟器端口已全部占用。");
            ConsolePorts.Add(consolePort);
        }

        var start = Configure(Emulator, ["-avd", Avd, "-port", consolePort.ToString(), "-no-snapshot",
            "-gpu", "auto", "-memory", "3072", "-netdelay", "none", "-netspeed", "full"]);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        var log = new EmulatorLog(profile.FilePath("emulator.log"));
        emulatorLog = log;
        emulator = Process.Start(start) ?? throw new IOException("无法启动安卓模拟器。");
        serial = $"emulator-{consolePort}";
        emulator.OutputDataReceived += (_, args) => log.Record(args.Data);
        emulator.ErrorDataReceived += (_, args) => log.Record(args.Data);
        emulator.BeginOutputReadLine();
        emulator.BeginErrorReadLine();
    }

    private async Task<string> BootState(CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(5));
        try { return await Device(["shell", "getprop", "sys.boot_completed"], wait.Token); }
        catch (IOException) { return ""; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return ""; }
    }

    internal async Task Install(string apk, CancellationToken token)
    {
        string result = await Device(["install", "-r", apk], token);
        if (!result.Split('\n').Any(line => line.Trim() == "Success"))
            throw new IOException("APK 安装失败：" + result);
    }

    internal Task OpenVpnSettings(CancellationToken token) =>
        Device(["shell", "am", "start", "-a", "android.settings.VPN_SETTINGS"], token);

    internal Task OpenStore(CancellationToken token) =>
        Device(["shell", "monkey", "-p", "com.android.vending", "-c", "android.intent.category.LAUNCHER", "1"], token);

    internal async Task<string[]> GetVpnApps(CancellationToken token)
    {
        string services = await Device(["shell", "cmd", "package", "query-services", "--brief", "--components",
            "-a", "android.net.VpnService"], token);
        return services.Split('\n').Select(line =>
            Regex.Match(line.Trim(), @"^([A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+)/"))
            .Where(match => match.Success).Select(match => match.Groups[1].Value).Distinct().Order().ToArray();
    }

    internal Task OpenVpnApp(string app, CancellationToken token)
    {
        if (!Regex.IsMatch(app, @"\A[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+\z"))
            throw new ArgumentException("VPN 应用名称无效。");
        return Device(["shell", "monkey", "-p", app, "-c", "android.intent.category.LAUNCHER", "1"], token);
    }

    internal async Task<bool?> CheckProxy(CancellationToken token)
    {
        if (ProxyPort == 0) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
            string result = await client.GetStringAsync(
                $"http://127.0.0.1:{ProxyPort}/_androidvpnbridge_status", timeout.Token);
            return result switch { "AndroidVpnBridge:ready" => true, "AndroidVpnBridge:waiting" => false, _ => null };
        }
        catch (HttpRequestException) { return null; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    private async Task SetUp(Action<string> progress, CancellationToken token)
    {
        Directory.CreateDirectory(Sdk);
        Directory.CreateDirectory(AvdHome);
        Directory.CreateDirectory(UserHome);
        Directory.CreateDirectory(Temp);
        if (Java == null)
            await InstallZip(JdkUrl, Paths.File("jdk"), "", JdkDigest, "正在下载 Java 运行组件", progress, token);
        if (!File.Exists(Path.Combine(Cli, "lib", "sdkmanager-classpath.jar")))
            await InstallZip(ToolsUrl, Cli, "cmdline-tools", ToolsDigest, "正在下载 Android 命令行工具", progress, token);

        if (!SdkReady)
        {
            progress("正在打开 Android SDK 安装窗口。请在该窗口确认许可，下载进度也会显示在那里。");
            var info = JavaTool("sdkmanager", "com.android.sdklib.tool.sdkmanager.SdkManagerCli",
                ["--sdk_root=" + Sdk, "platform-tools", "emulator", Image]);
            // Give the installer its own visible console for Google's interactive license prompts.
            info.CreateNoWindow = false;
            using var process = Process.Start(info) ?? throw new IOException("无法打开 Android SDK 安装窗口。");
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                await Task.Run(() => ChildProcess.Stop(process, true));
                throw;
            }
            if (process.ExitCode != 0 || !SdkReady)
                throw new IOException("Android SDK 尚未安装完成。请重试并检查安装窗口内的许可或下载提示。");
        }

        if (!HasAvd)
        {
            progress("正在创建安卓虚拟设备…");
            await ChildProcess.Run(JavaTool("avdmanager", "com.android.sdklib.tool.AvdManagerCli",
                ["create", "avd", "--name", Avd, "--package", Image, "--device", "pixel_6", "--force"]),
                token, "no" + Environment.NewLine);
            if (!HasAvd) throw new IOException("未找到刚创建的安卓虚拟设备。");
        }
    }

    private ProcessStartInfo JavaTool(string tool, string main, string[] arguments) =>
        Configure(Java ?? throw new IOException("未找到 Java 运行组件。"),
            ["-Xmx1024m", "-Djava.net.useSystemProxies=true", "-Djava.io.tmpdir=" + Temp,
                "-Dcom.android.sdkmanager.toolsdir=" + Cli, "-Dcom.android.sdklib.toolsdir=" + Cli,
                "-classpath", Path.Combine(Cli, "lib", tool + "-classpath.jar"), main, ..arguments]);

    private ProcessStartInfo Configure(string binary, string[] arguments)
    {
        var info = ChildProcess.Create(binary, arguments);
        info.Environment["ANDROID_HOME"] = Sdk;
        info.Environment["ANDROID_SDK_ROOT"] = Sdk;
        info.Environment["ANDROID_AVD_HOME"] = AvdHome;
        info.Environment["ANDROID_USER_HOME"] = UserHome;
        info.Environment["ANDROID_EMULATOR_HOME"] = UserHome;
        // The legacy settings roots conflict with ANDROID_USER_HOME in avdmanager.
        info.Environment.Remove("ANDROID_SDK_HOME");
        info.Environment.Remove("ANDROID_PREFS_ROOT");
        info.Environment["TMP"] = Temp;
        info.Environment["TEMP"] = Temp;
        return info;
    }

    private static async Task InstallZip(string url, string destination, string inner, string sha256,
        string label, Action<string> progress, CancellationToken token)
    {
        string temp = Paths.File("setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string zip = Path.Combine(temp, "package.zip");
        try
        {
            await DownloadZip(url, zip, label, progress, token);
            await using (var data = File.OpenRead(zip))
            {
                string digest = Convert.ToHexString(await SHA256.HashDataAsync(data, token));
                if (!digest.Equals(sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("下载文件的校验值不匹配，请重试。");
            }
            progress("正在解压运行组件…");
            string stage = Path.Combine(temp, "extract");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, stage), token);
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (Directory.Exists(destination))
                Directory.Move(destination, Path.Combine(temp, "old"));
            Directory.Move(inner.Length == 0 ? stage : Path.Combine(stage, inner), destination);
        }
        finally
        {
            // temp is a newly created directory under the app's per-user data folder.
            try { Directory.Delete(temp, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }


    private static async Task DownloadZip(string url, string zip, string label, Action<string> progress,
        CancellationToken token)
    {
        string host = new Uri(url).Host;
        try
        {
            progress($"{label}，正在通过当前网络连接到 {host}…");
            await DownloadAttempt(url, zip, label, progress, useProxy: true, token);
        }
        catch (Exception first) when (CanRetryDownload(first, token))
        {
            progress($"{label}，当前连接失败，正在尝试直连 {host}…\n{first.GetBaseException().Message}");
            try
            {
                await DownloadAttempt(url, zip, label, progress, useProxy: false, token);
            }
            catch (Exception second) when (CanRetryDownload(second, token))
            {
                throw new IOException($"{label}失败（{host}）\n当前网络：{first.GetBaseException().Message}\n直连：{second.GetBaseException().Message}", second);
            }
        }
    }

    private static bool CanRetryDownload(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested && error is HttpRequestException or HttpIOException
            or TimeoutException or OperationCanceledException;

    private static async Task DownloadAttempt(string url, string zip, string label, Action<string> progress,
        bool useProxy, CancellationToken token)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = useProxy })
            { Timeout = TimeSpan.FromMinutes(2) };
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var output = File.Create(zip);
        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        var update = Stopwatch.StartNew();
        string unit = response.Content.Headers.ContentLength is long bytes
            ? $" / {bytes / (1024d * 1024):F1} MB" : " MB";
        progress($"{label}（0.0{unit}）");
        while (true)
        {
            using var receive = CancellationTokenSource.CreateLinkedTokenSource(token);
            receive.CancelAfter(TimeSpan.FromSeconds(60));
            int count;
            try
            {
                count = await source.ReadAsync(buffer, receive.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("60 秒内未收到下载数据。");
            }
            if (count == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            total += count;
            if (update.ElapsedMilliseconds >= 1000)
            {
                progress($"{label}（{total / (1024d * 1024):F1}{unit}）");
                update.Restart();
            }
        }
    }

    public ValueTask DisposeAsync() => new(Task.Run(DisposeOnWorker));

    private async Task DisposeOnWorker()
    {
        try { await StopDevice(); }
        finally
        {
            ProxyPort = 0;
            lock (ConsolePorts) ConsolePorts.Remove(consolePort);
            emulatorLog?.Dispose();
        }
    }

    private async Task StopDevice()
    {
        if (serial != null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            if (ProxyPort != 0)
                await IgnoreFailure(() => Device(["forward", "--remove", $"tcp:{ProxyPort}"], timeout.Token));
            await IgnoreFailure(() => Device(["shell", "am", "force-stop", Agent], timeout.Token));
            if (emulator is { HasExited: false })
                await IgnoreFailure(() => Device(["emu", "kill"], timeout.Token));
        }
        if (emulator != null)
        {
            using (emulator)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(22));
                try { await emulator.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    ChildProcess.Stop(emulator, true);
                }
            }
        }
    }

    private static async Task IgnoreFailure(Func<Task> cleanup)
    {
        try { await cleanup(); }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }

    private sealed class EmulatorLog : IDisposable
    {
        private const int Capacity = 512 * 1024;
        private readonly StreamWriter writer;
        private readonly object gate = new();
        private string? lastLine;
        private string? failure;
        private int repeated;
        private int written;
        private bool disposed;

        internal EmulatorLog(string file) => writer = new StreamWriter(file, append: false) { AutoFlush = true };

        internal string? Failure
        {
            get { lock (gate) return failure; }
        }

        internal void Record(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (gate)
            {
                if (disposed) return;
                bool permissionError = line.Contains(".lock", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("(error: 5)", StringComparison.Ordinal);
                if (line == lastLine)
                {
                    if (++repeated >= 3 && permissionError)
                        failure = "模拟器无法写入配置目录。\n" + line;
                    return;
                }

                lastLine = line;
                repeated = 0;
                if (line.StartsWith("FATAL", StringComparison.Ordinal) || line.StartsWith("PANIC", StringComparison.Ordinal))
                    failure = line;

                if (written >= Capacity) return;
                int count = Math.Min(line.Length, Capacity - written);
                writer.WriteLine(line.AsSpan(0, count));
                written += count + Environment.NewLine.Length;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                writer.Dispose();
            }
        }
    }

    private Task<string> Device(string[] arguments, CancellationToken token) =>
        RunAdb(["-s", serial ?? throw new InvalidOperationException("安卓尚未启动。"), ..arguments], token);

    private Task<string> RunAdb(string[] arguments, CancellationToken token) =>
        ChildProcess.Run(Configure(Adb, arguments), token);
}
