namespace AndroidVpnBridge;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--guard", var port] && int.TryParse(port, out int number) && number is >= 1024 and <= 65535)
            return ProxyGuard.Run(number);

        using var mutex = new Mutex(false, @"Local\AndroidVpnBridge.App");
        try
        {
            if (!mutex.WaitOne(0))
            {
                MessageBox.Show("安卓 VPN 桥接正在运行。若刚关闭窗口，请等模拟器退出后再打开。",
                    "Android VPN Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
        }
        catch (AbandonedMutexException) { }

        try
        {
            Paths.Ensure();
            ApplicationConfiguration.Initialize();
            ProxyGuard.Recover();
            Application.Run(new BridgeWindows());
            return 0;
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Android VPN Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}

internal static class Paths
{
    private static readonly Lazy<string> DataLocation = new(ChooseHome);
    internal static string Home => DataLocation.Value;
    internal static string File(string name) => Path.Combine(Home, name);
    internal static void Ensure() => _ = Home;

    private static string ChooseHome()
    {
        string preferred = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AndroidVpnBridge");
        string portable = Path.Combine(AppContext.BaseDirectory, "AndroidVpnBridge-data");
        if (Directory.Exists(portable) && Directory.ResolveLinkTarget(portable, returnFinalTarget: true) is FileSystemInfo link)
            portable = link.FullName;
        bool preferPortable = InstalledSdk(portable) && !InstalledSdk(preferred);
        if (preferPortable && CanWrite(portable)) return portable;
        if (CanWrite(preferred)) return preferred;
        if (!preferPortable && CanWrite(portable)) return portable;
        throw new IOException("无法写入 Android VPN Bridge 的数据目录。请将 EXE 移到你有写入权限的文件夹。");
    }

    private static bool InstalledSdk(string folder) =>
        System.IO.File.Exists(Path.Combine(folder, "sdk", "emulator", "emulator.exe"));

    private static bool CanWrite(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            using var probe = new FileStream(Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
