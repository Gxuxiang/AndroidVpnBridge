using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AndroidVpnBridge;

internal sealed record ProxySettings(uint Flags, string Server, string Bypass);

internal static class WinInetProxy
{
    private const uint PerConnection = 75;
    private const uint Flags = 1;
    private const uint Server = 2;
    private const uint Bypass = 3;
    private const uint FlagsUi = 10;

    [StructLayout(LayoutKind.Explicit)]
    private struct Value
    {
        [FieldOffset(0)] internal uint Number;
        [FieldOffset(0)] internal IntPtr String;
        [FieldOffset(0)] private long fileTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Option
    {
        internal uint Id;
        internal Value Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OptionList
    {
        internal uint Size;
        internal IntPtr Connection;
        internal uint Count;
        internal uint Error;
        internal IntPtr Options;
    }

    [DllImport("wininet.dll", EntryPoint = "InternetQueryOptionW", SetLastError = true)]
    private static extern bool Query(IntPtr internet, uint option, ref OptionList buffer, ref uint size);

    [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", SetLastError = true)]
    private static extern bool Set(IntPtr internet, uint option, ref OptionList buffer, uint size);

    [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", SetLastError = true)]
    private static extern bool Notify(IntPtr internet, uint option, IntPtr buffer, uint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr handle);

    internal static ProxySettings Read()
    {
        try { return Read(FlagsUi); }
        catch (Win32Exception) { return Read(Flags); }
    }

    private static ProxySettings Read(uint flagOption)
    {
        var list = Allocate(flagOption, 0, IntPtr.Zero, IntPtr.Zero);
        try
        {
            uint size = list.Size;
            bool success = Query(IntPtr.Zero, PerConnection, ref list, ref size);
            int error = Marshal.GetLastWin32Error();
            Option flags = Get(list, 0);
            Option server = Get(list, 1);
            Option bypass = Get(list, 2);
            try
            {
                if (!success) throw new Win32Exception(error);
                return new ProxySettings(flags.Value.Number, Marshal.PtrToStringUni(server.Value.String) ?? "",
                    Marshal.PtrToStringUni(bypass.Value.String) ?? "");
            }
            finally
            {
                if (server.Value.String != IntPtr.Zero) GlobalFree(server.Value.String);
                if (bypass.Value.String != IntPtr.Zero) GlobalFree(bypass.Value.String);
            }
        }
        finally { Marshal.FreeHGlobal(list.Options); }
    }

    internal static void Write(ProxySettings settings)
    {
        IntPtr server = Marshal.StringToHGlobalUni(settings.Server);
        IntPtr bypass = Marshal.StringToHGlobalUni(settings.Bypass);
        var list = Allocate(Flags, settings.Flags, server, bypass);
        try
        {
            if (!Set(IntPtr.Zero, PerConnection, ref list, list.Size)) throw new Win32Exception();
            Notify(IntPtr.Zero, 39, IntPtr.Zero, 0); // INTERNET_OPTION_SETTINGS_CHANGED
            Notify(IntPtr.Zero, 37, IntPtr.Zero, 0); // INTERNET_OPTION_REFRESH
            Notify(IntPtr.Zero, 95, IntPtr.Zero, 0); // INTERNET_OPTION_PROXY_SETTINGS_CHANGED
        }
        finally
        {
            Marshal.FreeHGlobal(list.Options);
            Marshal.FreeHGlobal(server);
            Marshal.FreeHGlobal(bypass);
        }
    }

    private static OptionList Allocate(uint flagId, uint flags, IntPtr server, IntPtr bypass)
    {
        int size = Marshal.SizeOf<Option>();
        var list = new OptionList { Size = (uint)Marshal.SizeOf<OptionList>(), Count = 3,
            Options = Marshal.AllocHGlobal(size * 3) };
        var options = new[] {
            new Option { Id = flagId, Value = new Value { Number = flags } },
            new Option { Id = Server, Value = new Value { String = server } },
            new Option { Id = Bypass, Value = new Value { String = bypass } }
        };
        for (int index = 0; index < options.Length; index++)
            Marshal.StructureToPtr(options[index], list.Options + size * index, false);
        return list;
    }

    private static Option Get(OptionList list, int index) =>
        Marshal.PtrToStructure<Option>(list.Options + Marshal.SizeOf<Option>() * index);
}

internal sealed class ProxyGuard : IAsyncDisposable
{
    private sealed record Recovery(ProxySettings Original, ProxySettings Applied);
    private const byte StartCommand = 0x42;
    private readonly Process process;
    private static string Journal => Paths.File("proxy-recovery.json");

    private ProxyGuard(Process process) => this.process = process;

    internal static async Task<ProxyGuard> Start(int port, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var info = ChildProcess.Create(Environment.ProcessPath!, ["--guard", port.ToString()]);
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        Process process = Process.Start(info) ?? throw new IOException("无法启动代理恢复进程。");
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(new byte[] { StartCommand }, timeout.Token);
            await process.StandardInput.BaseStream.FlushAsync(timeout.Token);
            string? answer = await process.StandardOutput.ReadLineAsync(timeout.Token);
            if (answer != "ok") throw new IOException(answer ?? "代理恢复进程提前退出。");
            return new ProxyGuard(process);
        }
        catch
        {
            using (process)
            {
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
            }
            throw;
        }
    }

    internal static int Run(int port)
    {
        using Stream input = Console.OpenStandardInput();
        using Stream output = Console.OpenStandardOutput();
        if (input == Stream.Null || output == Stream.Null || input.ReadByte() != StartCommand) return 1;
        using var reply = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true };
        try
        {
            WithLease(() =>
            {
                RestoreJournal();
                ProxySettings original = WinInetProxy.Read();
                var applied = new ProxySettings(3, $"127.0.0.1:{port}", "");
                Save(new Recovery(original, applied));
                try
                {
                    WinInetProxy.Write(applied);
                    ProxySettings current = WinInetProxy.Read();
                    if (!IsApplied(current, applied))
                        throw new IOException("Windows 未应用代理设置。请从文件资源管理器直接运行此 EXE，并检查 Windows 代理是否受策略管理。");
                    reply.WriteLine("ok");
                    try { while (input.ReadByte() != -1) { } }
                    catch (IOException) { }
                }
                finally { RestoreJournal(); }
            });
            return 0;
        }
        catch (Exception error)
        {
            try { reply.WriteLine(error.Message.ReplaceLineEndings(" ")); }
            catch (IOException) { }
            return 1;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using (process)
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
            if (process.ExitCode != 0) Recover();
        }
    }

    internal void ReleaseForShutdown()
    {
        using (process)
        {
            process.StandardInput.Close();
            if (process.WaitForExit(3500) && process.ExitCode != 0) Recover();
        }
    }

    internal static void Recover() => WithLease(RestoreJournal);

    private static void WithLease(Action action)
    {
        using var mutex = new Mutex(false, @"Local\AndroidVpnBridge.Proxy");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(8)))
                throw new IOException("另一个 Android VPN Bridge 正在使用 Windows 代理。");
        }
        catch (AbandonedMutexException) { }
        try { action(); }
        finally { mutex.ReleaseMutex(); }
    }

    internal static bool UsesPort(int port) =>
        IsApplied(WinInetProxy.Read(), new ProxySettings(3, $"127.0.0.1:{port}", ""));

    private static bool IsApplied(ProxySettings current, ProxySettings applied) =>
        (current.Flags & 2) != 0 && (current.Flags & 12) == 0 &&
        string.Equals(current.Server, applied.Server, StringComparison.OrdinalIgnoreCase) &&
        current.Bypass == applied.Bypass;

    private static void RestoreJournal()
    {
        if (!File.Exists(Journal)) return;
        var saved = JsonSerializer.Deserialize<Recovery>(File.ReadAllText(Journal))
            ?? throw new IOException("代理恢复记录无法读取。");
        if (IsApplied(WinInetProxy.Read(), saved.Applied))
        {
            WinInetProxy.Write(saved.Original);
            if (WinInetProxy.Read() != saved.Original)
                throw new IOException("Windows 代理恢复后与原设置不一致。请重新启动此工具重试。");
        }
        File.Delete(Journal);
    }

    private static void Save(Recovery recovery)
    {
        string temporary = Journal + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, recovery);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, Journal, overwrite: true);
    }
}
