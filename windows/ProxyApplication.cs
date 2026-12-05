using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace AndroidVpnBridge;

internal sealed record ProxyApplication(string Executable)
{
    private string FileName => Path.GetFileName(Executable).ToLowerInvariant();

    internal bool HasSeparateBrowserProfile => FileName is "chrome.exe" or "msedge.exe" or "firefox.exe";

    internal bool RunsInTerminal => FileName == "codex.exe";
    internal bool IsChatGptDesktop => FileName == "chatgpt.exe";

    public string Label => FileName switch
    {
        "chrome.exe" => "Google Chrome",
        "msedge.exe" => "Microsoft Edge",
        "firefox.exe" => "Mozilla Firefox",
        "codex.exe" => "Codex CLI",
        "chatgpt.exe" => "ChatGPT 桌面端",
        _ => Path.GetFileName(Executable)
    };

    internal ProcessStartInfo CreateStartInfo(int port)
    {
        if (port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (!File.Exists(Executable)) throw new FileNotFoundException("找不到选中的应用。", Executable);

        string number = port.ToString(CultureInfo.InvariantCulture);
        string proxy = $"http://127.0.0.1:{number}";
        var info = RunsInTerminal ? CreateTerminal() : new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Executable)!
        };

        if (HasSeparateBrowserProfile)
        {
            // Use another profile when the port changes so an old browser process cannot reuse its old proxy.
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Executable.ToUpperInvariant())))[..16];
            string profile = Path.Combine(Paths.File("proxy-browser-profiles"), id, number);
            Directory.CreateDirectory(profile);

            if (FileName == "firefox.exe")
            {
                File.WriteAllText(Path.Combine(profile, "user.js"), $$"""
                    user_pref("network.proxy.type", 1);
                    user_pref("network.proxy.http", "127.0.0.1");
                    user_pref("network.proxy.http_port", {{number}});
                    user_pref("network.proxy.ssl", "127.0.0.1");
                    user_pref("network.proxy.ssl_port", {{number}});
                    user_pref("network.proxy.no_proxies_on", "localhost, 127.0.0.1, ::1");
                    """);
                info.ArgumentList.Add("-no-remote");
                info.ArgumentList.Add("-profile");
                info.ArgumentList.Add(profile);
                info.ArgumentList.Add("-new-window");
            }
            else
            {
                info.ArgumentList.Add("--user-data-dir=" + profile);
                info.ArgumentList.Add("--proxy-server=" + proxy);
                info.ArgumentList.Add("--no-first-run");
                info.ArgumentList.Add("--no-default-browser-check");
                info.ArgumentList.Add("--new-window");
            }

            info.ArgumentList.Add("about:blank");
        }
        else
        {
            info.Environment["HTTP_PROXY"] = proxy;
            info.Environment["HTTPS_PROXY"] = proxy;
            info.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
            if (IsChatGptDesktop)
                info.ArgumentList.Add("--proxy-server=" + proxy);
        }

        return info;
    }

    private ProcessStartInfo CreateTerminal()
    {
        string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");
        const string script = """
            $Host.UI.RawUI.WindowTitle = 'Codex CLI - Android VPN Bridge'
            Write-Host "Android VPN proxy: $env:HTTPS_PROXY"
            & $env:ANDROIDVPNBRIDGE_CODEX_EXE --no-daemon
            if ($LASTEXITCODE -ne 0) {
                Write-Host "Codex exited with code $LASTEXITCODE."
            }
            """;
        var info = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        info.Environment["ANDROIDVPNBRIDGE_CODEX_EXE"] = Executable;
        if (info.Environment.TryGetValue("TERM", out string? terminal) &&
            string.Equals(terminal, "dumb", StringComparison.OrdinalIgnoreCase))
            info.Environment.Remove("TERM");
        foreach (string option in new[] { "-NoLogo", "-NoProfile", "-NoExit", "-EncodedCommand" })
            info.ArgumentList.Add(option);
        info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        return info;
    }
}

internal static class ProxyApplications
{
    private static string SavedApps => Paths.File("proxy-apps.txt");

    private static readonly (string Exe, string RelativePath)[] Browsers =
    [
        ("chrome.exe", @"Google\Chrome\Application\chrome.exe"),
        ("msedge.exe", @"Microsoft\Edge\Application\msedge.exe"),
        ("firefox.exe", @"Mozilla Firefox\firefox.exe")
    ];

    internal static ProxyApplication[] Load()
    {
        var paths = new List<string>();
        foreach (var (exe, relativePath) in Browsers)
        {
            string? found = BrowserPaths(exe, relativePath).FirstOrDefault(File.Exists);
            if (found != null) paths.Add(found);
        }

        paths.AddRange(ReadSaved());
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).Select(path => new ProxyApplication(path)).ToArray();
    }

    internal static void Add(string path)
    {
        if (!IsApplication(path)) throw new IOException("请选择一个已安装的 Windows .exe 文件。");
        string[] entries = ReadSaved().Append(path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string staging = SavedApps + ".tmp";
        File.WriteAllLines(staging, entries);
        File.Move(staging, SavedApps, overwrite: true);
    }

    private static string[] ReadSaved()
    {
        if (!File.Exists(SavedApps)) return [];
        return File.ReadAllLines(SavedApps).Where(IsApplication).ToArray();
    }

    private static bool IsApplication(string path) => Path.IsPathFullyQualified(path) &&
        string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    private static IEnumerable<string> BrowserPaths(string exe, string relativePath)
    {
        string? registered = Registry.GetValue(
            $@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\App Paths\{exe}", "", null) as string
            ?? Registry.GetValue(
                $@"HKEY_LOCAL_MACHINE\Software\Microsoft\Windows\CurrentVersion\App Paths\{exe}", "", null) as string;
        if (!string.IsNullOrWhiteSpace(registered))
            yield return Environment.ExpandEnvironmentVariables(registered.Trim('"'));

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), relativePath);
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), relativePath);
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), relativePath);
    }
}
