using System.Security.Cryptography;
using System.Text;

namespace AndroidVpnBridge;

internal sealed record BridgeProfile
{
    private const string DefaultName = "默认";
    internal static BridgeProfile Default => new(DefaultName, Paths.Home, "AndroidVpnBridge", true);
    private static string ProfilesHome => Paths.File("profiles");

    private BridgeProfile(string name, string home, string avdName, bool isDefault)
    {
        Name = name;
        Home = home;
        AvdName = avdName;
        IsDefault = isDefault;
    }

    internal string Name { get; }
    internal string Home { get; }
    internal string AvdName { get; }
    internal bool IsDefault { get; }
    internal string FilePath(string name) => Path.Combine(Home, name);
    internal string ProxyPortFile => FilePath("proxy-port.txt");

    internal HashSet<int> OtherProxyPorts()
    {
        IEnumerable<string> folders = Directory.Exists(ProfilesHome)
            ? Directory.EnumerateDirectories(ProfilesHome).Prepend(Paths.Home)
            : [Paths.Home];
        return folders.Where(folder => !string.Equals(folder, Home, StringComparison.OrdinalIgnoreCase))
            .Select(folder => Path.Combine(folder, "proxy-port.txt")).Where(File.Exists)
            .Select(file => int.TryParse(File.ReadAllText(file), out int port) ? port : 0)
            .Where(port => port is >= 1024 and <= 65535).ToHashSet();
    }

    internal static BridgeProfile Open(string input)
    {
        string name = input.Trim().Normalize();
        if (name.Length is 0 or > 30 || name.Any(character => !char.IsLetterOrDigit(character) &&
            character is not (' ' or '-' or '_')))
            throw new ArgumentException("配置名需为 1–30 个字符，可使用文字、数字、空格、横线和下划线。");
        if (name == DefaultName) return Default;

        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())))[..24];
        string home = Path.Combine(ProfilesHome, id);
        Directory.CreateDirectory(home);
        string nameFile = Path.Combine(home, "name.txt");
        if (File.Exists(nameFile))
            name = File.ReadAllText(nameFile);
        else
            File.WriteAllText(nameFile, name);
        return new BridgeProfile(name, home, "AndroidVpnBridge_" + id, false);
    }

    internal static string[] Names() => Directory.Exists(ProfilesHome)
        ? [DefaultName, .. Directory.EnumerateDirectories(ProfilesHome)
            .Select(folder => Path.Combine(folder, "name.txt")).Where(File.Exists)
            .Select(File.ReadAllText).Order(StringComparer.CurrentCultureIgnoreCase)]
        : [DefaultName];
}
