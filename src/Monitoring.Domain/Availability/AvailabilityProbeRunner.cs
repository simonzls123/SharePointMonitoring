using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace Monitoring.Domain.Availability;

public sealed record AvailabilityProbeSpec(
    string Url,
    string ProbeKind = "Page",
    int ExpectedStatusMin = 200,
    int ExpectedStatusMax = 399,
    int TimeoutSeconds = 20);

public sealed record AvailabilityProbeOutcome
{
    public DateTime StartedUtc { get; init; }
    public DateTime CompletedUtc { get; init; }
    public bool Success { get; init; }
    public int? StatusCode { get; init; }
    public int? DnsMs { get; init; }
    public int? ConnectMs { get; init; }
    public int? TlsMs { get; init; }
    public int? TtfbMs { get; init; }
    public int? DownloadMs { get; init; }
    public int TotalMs { get; init; }
    public int BytesRead { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ServerHeader { get; init; }
}

/// <summary>
/// 只读合成事务探针。分别测量 DNS、TCP、TLS、TTFB 和下载时间；只读取少量字节，
/// 不解析、不保存业务文档内容。HTTP 仍由 HttpClient 发起，前面的连接测量用于分层定位
/// 入口、证书和网络耗时，不会复用为业务连接。
/// </summary>
public sealed class AvailabilityProbeRunner
{
    private readonly HttpClient _http;
    public AvailabilityProbeRunner(HttpClient? http = null)
    {
        _http = http ?? new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        });
    }

    public async Task<AvailabilityProbeOutcome> RunAsync(
        AvailabilityProbeSpec spec, CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        var total = Stopwatch.StartNew();
        int? dnsMs = null;
        int? connectMs = null;
        int? tlsMs = null;
        int? ttfbMs = null;
        int? downloadMs = null;
        var bytes = 0;
        try
        {
            if (!Uri.TryCreate(spec.Url, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") ||
                string.IsNullOrWhiteSpace(uri.Host))
                throw new ArgumentException("探针 URL 必须是 http/https 绝对地址");
            if (!string.IsNullOrEmpty(uri.UserInfo))
                throw new ArgumentException("探针 URL 不允许包含用户名或密码");

            var timeout = TimeSpan.FromSeconds(Math.Clamp(spec.TimeoutSeconds, 1, 120));
            if (!IPAddress.TryParse(uri.DnsSafeHost, out var parsedAddress))
            {
                var dns = Stopwatch.StartNew();
                var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
                dns.Stop();
                dnsMs = ToMs(dns.Elapsed);
                if (addresses.Length == 0) throw new HttpRequestException("DNS 未返回地址");
                parsedAddress = addresses[0];
            }

            using (var tcp = new TcpClient())
            {
                var connect = Stopwatch.StartNew();
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(timeout);
                await tcp.ConnectAsync(parsedAddress, uri.Port, connectCts.Token).ConfigureAwait(false);
                connect.Stop();
                connectMs = ToMs(connect.Elapsed);

                if (uri.Scheme == "https")
                {
                    var tls = Stopwatch.StartNew();
                    using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = uri.IdnHost
                    }, connectCts.Token).ConfigureAwait(false);
                    tls.Stop();
                    tlsMs = ToMs(tls.Elapsed);
                }
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("SharePointMonitoring-AvailabilityProbe/1.0");
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
            {
                NoCache = true,
                NoStore = true
            };
            var maxBytes = string.Equals(spec.ProbeKind, "Document", StringComparison.OrdinalIgnoreCase)
                ? 64 * 1024
                : 4096;
            if (maxBytes > 0)
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, maxBytes - 1);

            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestCts.CancelAfter(timeout);
            var requestStarted = Stopwatch.StartNew();
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                requestCts.Token).ConfigureAwait(false);
            requestStarted.Stop();
            ttfbMs = ToMs(requestStarted.Elapsed);

            var status = (int)response.StatusCode;
            var expected = status >= Math.Clamp(spec.ExpectedStatusMin, 100, 599)
                           && status <= Math.Clamp(spec.ExpectedStatusMax, 100, 599);
            await using (var stream = await response.Content.ReadAsStreamAsync(requestCts.Token).ConfigureAwait(false))
            {
                var buffer = new byte[4096];
                var readStarted = Stopwatch.StartNew();
                while (bytes < maxBytes)
                {
                    var want = Math.Min(buffer.Length, maxBytes - bytes);
                    var n = await stream.ReadAsync(buffer.AsMemory(0, want), requestCts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    bytes += n;
                }
                readStarted.Stop();
                downloadMs = ToMs(readStarted.Elapsed);
            }
            total.Stop();
            return new AvailabilityProbeOutcome
            {
                StartedUtc = started,
                CompletedUtc = DateTime.UtcNow,
                Success = expected,
                StatusCode = status,
                DnsMs = dnsMs,
                ConnectMs = connectMs,
                TlsMs = tlsMs,
                TtfbMs = ttfbMs,
                DownloadMs = downloadMs,
                TotalMs = ToMs(total.Elapsed),
                BytesRead = bytes,
                ErrorCode = expected ? null : "UnexpectedStatus",
                ErrorMessage = expected ? null : $"HTTP {status} 不在期望范围 {spec.ExpectedStatusMin}-{spec.ExpectedStatusMax}",
                ServerHeader = response.Headers.Server.ToString() is { Length: > 0 } server ? server[..Math.Min(200, server.Length)] : null
            };
        }
        catch (OperationCanceledException)
        {
            total.Stop();
            return Failure(started, total, dnsMs, connectMs, tlsMs, ttfbMs, downloadMs, bytes,
                "Timeout", "探针超过超时时间");
        }
        catch (Exception ex)
        {
            total.Stop();
            return Failure(started, total, dnsMs, connectMs, tlsMs, ttfbMs, downloadMs, bytes,
                ex.GetType().Name, ex.Message.Length <= 2000 ? ex.Message : ex.Message[..2000]);
        }
    }

    private static AvailabilityProbeOutcome Failure(
        DateTime started, Stopwatch total, int? dns, int? connect, int? tls, int? ttfb, int? download,
        int bytes, string code, string message)
        => new()
        {
            StartedUtc = started,
            CompletedUtc = DateTime.UtcNow,
            Success = false,
            DnsMs = dns,
            ConnectMs = connect,
            TlsMs = tls,
            TtfbMs = ttfb,
            DownloadMs = download,
            TotalMs = ToMs(total.Elapsed),
            BytesRead = bytes,
            ErrorCode = code,
            ErrorMessage = message
        };

    private static int ToMs(TimeSpan elapsed)
        => (int)Math.Clamp(Math.Round(elapsed.TotalMilliseconds), 0, int.MaxValue);
}
