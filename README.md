# Android VPN Bridge

Android VPN Bridge 是一个 Windows 工具。它在 Android 模拟器里运行用户选择的 VPN，再通过本机 HTTP 代理把选定的 Windows 应用接入该 VPN。

## 使用

1. 从构建输出运行 **AndroidVpnBridge.exe**。首次启动按提示下载 Android 模拟器和系统镜像，并确认 Android SDK 许可。
2. 在模拟器里安装并连接 VPN。可以从桥接窗口选择本机的 APK，也可以在模拟器里安装。
3. 在 **按应用使用代理** 中选应用，再点 **用安卓代理打开**。浏览器会打开独立窗口。ChatGPT 桌面端要完全退出后再由桥接器启动。其他应用可以选择自己的 .exe，前提是应用支持 HTTP_PROXY 和 HTTPS_PROXY。

**诊断与流量** 提供网站和视频分段测试、代理出口 IP 信息以及桥接流量统计。IP 地址默认隐藏。点击查询出口时，程序会经代理查询 ipapi.co，并在失败时使用 Cloudflare 查到的基本信息。

**接入 Windows 代理** 是可以手动启用的模式，覆盖使用系统代理的程序。关闭桥接器或点 **恢复 Windows 网络** 可以恢复此前的系统代理设置。

### 同时使用多个 VPN

点击 **打开其他配置…**，选择已保存的配置，或输入新名称。每个配置会打开独立的桥接窗口和安卓模拟器，使用自己的代理端口，并共享已下载的 SDK 和系统镜像。默认配置会继续使用原来的模拟器。

默认配置运行时，其他配置启动后会安装其中缺少的应用。也可以在其他窗口里点 **同步默认应用** 重新检查。同步使用应用安装包，每台模拟器的登录和 VPN 节点设置独立保存。

例如，在默认模拟器里连接 V2VPN 的美国节点，从该窗口启动 ChatGPT 桌面端。再打开 **白鲸-香港** 配置，在新模拟器里安装并连接白鲸的香港节点，从该窗口启动 Antigravity。打开前先完全退出两个应用各自原来的实例。两边的出口可以在各自的 **诊断与流量 → 查询出口** 查看。关闭任一配置窗口会断开使用该配置的应用。只有默认配置提供 Windows 系统代理开关。

## 从源码构建

准备 Windows x64、.NET 10 SDK、JDK 21、Android SDK Platform 35 和 Android SDK Build-Tools 35.0.0。在仓库根目录运行 PowerShell，并将示例路径改成你的实际安装路径：

```powershell
$jdk = 'C:\path\to\jdk-21'
$sdk = 'C:\path\to\Android\Sdk'
$build = @{
    Jdk = $jdk
    PlatformJar = Join-Path $sdk 'platforms\android-35\android.jar'
    BuildTools = Join-Path $sdk 'build-tools\35.0.0'
    SigningKey = Join-Path $env:LOCALAPPDATA 'AndroidVpnBridge-dev.jks'
}
.\Build-Android.ps1 @build
dotnet publish .\windows\AndroidVpnBridge.csproj -c Release -o .\release
```

第一条命令会生成并验证 android/agent.apk，缺少密钥时会创建本地开发签名。使用同一个签名密钥才能覆盖更新之前安装的代理 APK。第二条命令把 APK 嵌入 release/AndroidVpnBridge.exe，生成 Windows x64 自包含程序。

## 本机回归测试

构建后，用 PowerShell 7 和 Python 运行下面的脚本。代理测试使用本机测试服务器，终端测试使用系统自带的命令行程序作为测试替身。

```powershell
$dll = (Resolve-Path '.\windows\bin\Release\net10.0-windows\win-x64\AndroidVpnBridge.dll').Path
python .\proxy-app-smoke.py (Get-Command pwsh).Source .\proxy-app-smoke.ps1 $dll
.\terminal-smoke.ps1 -AssemblyPath $dll
```
