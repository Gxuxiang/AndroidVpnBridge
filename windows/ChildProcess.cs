using System.Diagnostics;

namespace AndroidVpnBridge;

internal static class ChildProcess
{
    internal static ProcessStartInfo Create(string binary, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(binary) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    internal static async Task<string> Run(ProcessStartInfo info, CancellationToken token, string? input = null)
    {
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.RedirectStandardInput = input != null;
        using var process = Process.Start(info) ?? throw new IOException("无法启动 " + info.FileName);
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        try
        {
            if (input != null)
            {
                await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            Stop(process, true);
            throw;
        }

        string result = (await output).Trim();
        string error = (await errors).Trim();
        if (process.ExitCode != 0)
            throw new IOException(string.Join(Environment.NewLine, new[] { result, error }.Where(x => x.Length > 0))
                is { Length: > 0 } message ? message : $"{Path.GetFileName(info.FileName)} 退出代码 {process.ExitCode}");
        return result;
    }

    internal static void Stop(Process process, bool tree = false)
    {
        try { if (!process.HasExited) process.Kill(tree); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
    }
}
