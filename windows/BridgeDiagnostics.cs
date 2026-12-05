using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace AndroidVpnBridge;

internal sealed record TrafficTotals(string Session, long Upload, long Download, int Connections, long MemoryKiB);

internal sealed record ExitInfo(string Address, string Country, string Region, string City,
    string Organization, string Asn, string TimeZone, string Source);

internal sealed record WebsiteTarget(string Label, Uri Address, bool Custom, bool TestRange = false)
{
    internal static Uri? Parse(string input)
    {
        string address = input.Trim();
        if (address.Length is 0 or > 2048) return null;
        if (!address.Contains("://", StringComparison.Ordinal)) address = "https://" + address;
        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.Host.Length > 0
            && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }
}

internal static class BridgeDiagnostics
{
    private static readonly HttpClient Local = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(2),
        MaxResponseContentBufferSize = 8 * 1024
    };

    private sealed class BridgeProxy(int port) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => new($"http://127.0.0.1:{port}");
        public bool IsBypassed(Uri destination) => false;
    }

    internal static HttpClient ProxiedClient(int port)
    {
        if (port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var http = new HttpClient(new SocketsHttpHandler
        {
            Proxy = new BridgeProxy(port),
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 64 * 1024 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AndroidVpnBridge/1.2");
        return http;
    }

    internal static async Task<(TimeSpan Elapsed, int Status, int BytesRead)> TestWebsite(
        HttpClient client, WebsiteTarget site, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        using var request = new HttpRequestMessage(HttpMethod.Get, site.Address);
        if (site.TestRange)
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 65535);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        int bytes = 0;
        if (site.TestRange && response.IsSuccessStatusCode)
        {
            using var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            bodyTimeout.CancelAfter(TimeSpan.FromSeconds(8));
            await using var stream = await response.Content.ReadAsStreamAsync(bodyTimeout.Token);
            var buffer = new byte[64 * 1024];
            bytes = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, bodyTimeout.Token);
        }
        return (Stopwatch.GetElapsedTime(start), (int)response.StatusCode, bytes);
    }

    internal static async Task<ExitInfo> ReadExit(int port, CancellationToken token)
    {
        using var client = ProxiedClient(port);
        try
        {
            string response = await client.GetStringAsync("https://ipapi.co/json/", token);
            using var json = JsonDocument.Parse(response);
            JsonElement value = json.RootElement;
            string address = Field(value, "ip");
            if (!IPAddress.TryParse(address, out _)) throw new IOException("IP 查询服务未返回有效地址。");
            return new ExitInfo(address, Field(value, "country_name"), Field(value, "region"),
                Field(value, "city"), Field(value, "org"), Field(value, "asn"),
                Field(value, "timezone"), "ipapi.co");
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            string trace = await client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", token);
            string[] lines = trace.Split('\n', StringSplitOptions.TrimEntries);
            string address = lines.FirstOrDefault(line => line.StartsWith("ip=", StringComparison.Ordinal))?[3..] ?? "";
            string country = lines.FirstOrDefault(line => line.StartsWith("loc=", StringComparison.Ordinal))?[4..] ?? "";
            if (!IPAddress.TryParse(address, out _)) throw new IOException("IP 查询服务未返回有效地址。");
            return new ExitInfo(address, country, "", "", "", "", "", "Cloudflare");
        }
    }

    internal static async Task<TrafficTotals> ReadTraffic(int port, CancellationToken token) =>
        await Local.GetFromJsonAsync<TrafficTotals>($"http://127.0.0.1:{port}/_androidvpnbridge_stats", token)
            ?? throw new IOException("代理未返回流量数据。");

    private static string Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item)
            && item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : "";
}
