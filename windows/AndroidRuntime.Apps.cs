using System.Text.RegularExpressions;

namespace AndroidVpnBridge;

internal sealed partial class AndroidRuntime
{
    internal async Task<string> ImportDefaultApps(Action<string> progress, CancellationToken token)
    {
        string? source = await FindEmulator(BridgeProfile.Default.AvdName, token);
        if (source == null)
            return "打开默认配置后，可点击“同步默认应用”安装其中的应用。";
        if (source == serial)
            throw new InvalidOperationException("请选择一个独立配置同步应用。");
        if (await RunAdb(["-s", source, "shell", "getprop", "sys.boot_completed"], token) != "1")
            return "默认模拟器正在开机。开机后可点击“同步默认应用”。";

        string packageList = await RunAdb(["-s", source, "shell", "pm", "list", "packages", "-3", "--user", "0"], token);
        string installedList = await Device(["shell", "pm", "list", "packages", "--user", "0"], token);
        string[] missing = ReadPackages(packageList).Except(ReadPackages(installedList), StringComparer.Ordinal)
            .Where(package => package != Agent).Order(StringComparer.Ordinal).ToArray();
        if (missing.Length == 0) return "默认配置中的应用已齐全。";

        string staging = Path.Combine(Temp, "app-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        int installed = 0;
        var failed = new List<string>();
        try
        {
            for (int index = 0; index < missing.Length; index++)
            {
                string package = missing[index];
                progress($"正在预装默认配置的应用（{index + 1}/{missing.Length}）\n{package}");
                try
                {
                    await ImportPackage(source, package, staging, token);
                    installed++;
                }
                catch (IOException error)
                {
                    failed.Add(package);
                    progress($"未能预装 {package}：{error.Message}");
                }
            }
        }
        finally
        {
            try { Directory.Delete(staging); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return failed.Count == 0
            ? $"已预装 {installed} 个应用。"
            : $"已预装 {installed} 个应用。{failed.Count} 个安装失败：{string.Join("、", failed)}";
    }

    private async Task ImportPackage(string source, string package, string staging, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var localPaths = new List<string>();
        try
        {
            string listed = await RunAdb(["-s", source, "shell", "pm", "path", "--user", "0", package], timeout.Token);
            string[] paths = listed.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (paths.Length == 0 || paths.Any(line => !Regex.IsMatch(line,
                @"\Apackage:/data/app/(?:[A-Za-z0-9_~=-][A-Za-z0-9_.~=-]*/)+[A-Za-z0-9_][A-Za-z0-9_.-]*\.apk\z")))
                throw new IOException("默认模拟器未返回有效的 APK 路径。");

            foreach (string path in paths)
            {
                string local = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".apk");
                localPaths.Add(local);
                await RunAdb(["-s", source, "pull", path["package:".Length..], local], timeout.Token);
            }

            // Install the base and all splits together. -R protects an app installed while the import was running.
            string result = await Device(["install-multiple", "-R", "--user", "0", "--pkg", package, ..localPaths], timeout.Token);
            if (!result.Split('\n', StringSplitOptions.TrimEntries).Contains("Success"))
                throw new IOException("APK 安装失败：" + result);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("复制或安装 APK 超时。");
        }
        finally
        {
            foreach (string local in localPaths)
            {
                try { File.Delete(local); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static IEnumerable<string> ReadPackages(string list) =>
        list.Split('\n', StringSplitOptions.TrimEntries).Where(line =>
            Regex.IsMatch(line, @"\Apackage:[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)*\z"))
            .Select(line => line["package:".Length..]);
}
