using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Hisui.Pdf.Core.Services;

/// <summary>The bounds of one issuer download (<see cref="IssuerFetcher"/>).</summary>
/// <param name="MaxRedirects">Redirects followed per address, each target checked as the address was.</param>
/// <param name="ConnectTimeout">Longest wait for one connection.</param>
/// <param name="PerAddressTimeout">Longest time spent on one address, redirects included.</param>
/// <param name="PerCheckTimeout">Longest time spent downloading in one check, from its first request.</param>
/// <param name="MaxResponseBytes">Largest response body accepted (larger: refused, not truncated).</param>
/// <param name="MaxAddresses">Most distinct addresses requested in one check.</param>
/// <param name="MaxIssuerLevels">Most issuer levels downloaded for one certificate chain.</param>
/// <param name="MaxCertificatesPerResponse">Most certificates read from one PKCS#7 bundle.</param>
internal sealed record IssuerFetchLimits(int MaxRedirects, TimeSpan ConnectTimeout, TimeSpan PerAddressTimeout, TimeSpan PerCheckTimeout,
    int MaxResponseBytes, int MaxAddresses, int MaxIssuerLevels, int MaxCertificatesPerResponse)
{
    /// <summary>The limits of issue #78.</summary>
    public static IssuerFetchLimits Default { get; } = new(
        MaxRedirects: 2,
        ConnectTimeout: TimeSpan.FromSeconds(5),
        PerAddressTimeout: TimeSpan.FromSeconds(10),
        PerCheckTimeout: TimeSpan.FromSeconds(20),
        MaxResponseBytes: 64 * 1024,
        MaxAddresses: 8,
        MaxIssuerLevels: 4,
        MaxCertificatesPerResponse: 16);
}

/// <summary>
/// Downloads the issuer certificates a document's certificates point to (authority information access, caIssuers),
/// for one check the user asked for (<see cref="Model.CertificateRetrieval.DownloadIssuers"/>). One instance per check:
/// what it fetched lives in its memory only (never in a certificate store) and goes with it.
/// <para>Only http and https addresses with a host and no user information are requested. No credentials, cookies,
/// client certificates or proxy are used; no content encoding is accepted. Each address is requested once per check;
/// at most <see cref="IssuerFetchLimits.MaxAddresses"/> addresses, with <see cref="IssuerFetchLimits.MaxRedirects"/>
/// redirects each (every target checked again), within the time and size limits. Connections go only to addresses the
/// rule allows (<see cref="IsRefused"/>: no loopback, link-local, unspecified, multicast, broadcast or reserved
/// address), checked on the very address connected to, so a name resolving elsewhere later changes nothing. Private
/// network addresses are allowed (company certificate authorities). Accepted bodies: one DER certificate, a PKCS#7
/// certificate bundle, or one PEM certificate. Any failure counts as nothing fetched.</para>
/// </summary>
internal sealed class IssuerFetcher : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _allowLoopback;
    private readonly Dictionary<string, X509Certificate2[]> _fetched = new(StringComparer.Ordinal);
    private readonly List<X509Certificate2> _owned = [];
    private CancellationTokenSource? _check;

    /// <param name="allowLoopback">Tests only: loopback addresses are allowed too (the production rule refuses them).</param>
    public IssuerFetcher(IssuerFetchLimits limits, bool allowLoopback = false)
    {
        Limits = limits;
        _allowLoopback = allowLoopback;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            Credentials = null,
            DefaultProxyCredentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = limits.ConnectTimeout,
            MaxResponseHeadersLength = 16, // KiB
            MaxConnectionsPerServer = 1,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = ConnectAsync,
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = null,
                LocalCertificateSelectionCallback = (_, _, _, _, _) => null!,
                // The server's own chain is built offline too: the Windows chain engine downloads nothing here.
                CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck,
                },
            },
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public IssuerFetchLimits Limits { get; }

    /// <summary>Distinct addresses requested so far in this check.</summary>
    public int AddressesRequested => _fetched.Count;

    /// <summary>The http or https address <paramref name="url"/> names, with a host and no user information; null for
    /// any other (ldap, file, ftp, relative, credentials…).</summary>
    public static Uri? WebAddress(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? WebAddress(uri) : null;

    private static Uri? WebAddress(Uri uri) =>
        uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.UserInfo.Length == 0 &&
        uri.Host.Length > 0 && !uri.IsUnc && !uri.IsFile
            ? uri : null;

    /// <summary>The production rule: true for an address the download never connects to (loopback, link-local,
    /// unspecified, multicast; for IPv4 also "this network" 0/8, the reserved 240/4 and broadcast; for IPv6 also the
    /// deprecated site-local fec0::/10). IPv6 addresses carrying an IPv4 address (IPv4-mapped, IPv4-compatible, NAT64
    /// 64:ff9b::/96, 6to4 2002::/16) are judged as that IPv4 address.</summary>
    public static bool IsRefused(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        switch (address.AddressFamily)
        {
            case AddressFamily.InterNetwork:
                var b = address.GetAddressBytes();
                return b[0] == 0 || b[0] == 127 || (b[0] == 169 && b[1] == 254) || b[0] >= 224;
            case AddressFamily.InterNetworkV6:
                if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback) || address.IsIPv6LinkLocal ||
                    address.IsIPv6Multicast || address.IsIPv6SiteLocal) // fec0::/10, deprecated
                    return true;
                // Forms carrying an IPv4 address, which the network may translate to it: judged as that address.
                var v6 = address.GetAddressBytes();
                // ::a.b.c.d (IPv4-compatible, deprecated)
                if (v6.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
                    return IsRefused(new IPAddress(v6.AsSpan(12, 4)));
                // 64:ff9b::a.b.c.d (NAT64 well-known prefix, RFC 6052)
                if (v6.AsSpan(0, 12).SequenceEqual((ReadOnlySpan<byte>)[0x00, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0]))
                    return IsRefused(new IPAddress(v6.AsSpan(12, 4)));
                // 2002:aabb:ccdd::/48 (6to4, RFC 3056)
                if (v6[0] == 0x20 && v6[1] == 0x02)
                    return IsRefused(new IPAddress(v6.AsSpan(2, 4)));
                return false;
            default:
                return true;
        }
    }

    private bool Allowed(IPAddress address) => !IsRefused(address) || (_allowLoopback && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address));

    /// <summary>
    /// The certificates found at the first of <paramref name="addresses"/> that holds <paramref name="child"/>'s issuer
    /// (a certificate whose subject is its issuer name), with whatever else that response carried; empty when none
    /// does or the check's limits are spent. Each address is requested at most once per check (a second ask gets the
    /// first answer). Throws <see cref="OperationCanceledException"/> only for <paramref name="ct"/>.
    /// </summary>
    public IReadOnlyList<X509Certificate2> FetchIssuer(X509Certificate2 child, IEnumerable<Uri> addresses, CancellationToken ct)
    {
        foreach (var address in addresses)
        {
            ct.ThrowIfCancellationRequested();
            var key = address.AbsoluteUri;
            if (!_fetched.TryGetValue(key, out var certificates))
            {
                if (_fetched.Count >= Limits.MaxAddresses) break;
                _check ??= StartCheck();
                if (_check.IsCancellationRequested) break;
                _fetched[key] = certificates = FetchAsync(address, ct).GetAwaiter().GetResult();
                _owned.AddRange(certificates);
            }
            if (certificates.Any(c => c.SubjectName.RawData.AsSpan().SequenceEqual(child.IssuerName.RawData)))
                return certificates;
        }
        return [];
    }

    private CancellationTokenSource StartCheck()
    {
        var cts = new CancellationTokenSource();
        cts.CancelAfter(Limits.PerCheckTimeout);
        return cts;
    }

    private async Task<X509Certificate2[]> FetchAsync(Uri uri, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, _check!.Token);
        limit.CancelAfter(Limits.PerAddressTimeout);
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (redirects >= Limits.MaxRedirects || response.Headers.Location is not { } location) return [];
                    if (WebAddress(location.IsAbsoluteUri ? location : new Uri(uri, location)) is not { } next) return [];
                    uri = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode) return [];
                if (response.Content.Headers.ContentLength > Limits.MaxResponseBytes) return [];
                if (response.Content.Headers.ContentEncoding.Count > 0) return [];
                await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                var body = await ReadAtMostAsync(stream, Limits.MaxResponseBytes, limit.Token).ConfigureAwait(false);
                return body is null ? [] : Parse(body, Limits.MaxCertificatesPerResponse);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return []; } // a time limit
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or InvalidOperationException or UriFormatException)
        {
            return [];
        }
    }

    /// <summary>The whole body, or null when it holds more than <paramref name="max"/> bytes.</summary>
    private static async Task<byte[]?> ReadAtMostAsync(Stream stream, int max, CancellationToken ct)
    {
        var buffer = new byte[max + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) return buffer[..read];
            read += n;
        }
        return null;
    }

    /// <summary>One DER certificate, a PKCS#7 certificate bundle (at most <paramref name="maxCertificates"/>), or one PEM
    /// certificate; nothing for anything else.</summary>
    internal static X509Certificate2[] Parse(byte[] body, int maxCertificates)
    {
        try
        {
            var start = body.AsSpan().IndexOfAnyExcept(" \t\r\n"u8);
            if (start < 0) return [];
            if (body.AsSpan(start).StartsWith("-----BEGIN "u8))
            {
                var text = Encoding.ASCII.GetString(body);
                if (CountOf(text, "-----BEGIN ") != 1 || !text.AsSpan(start).StartsWith("-----BEGIN CERTIFICATE-----")) return [];
                return [X509Certificate2.CreateFromPem(text)];
            }
            if (body[start] != 0x30) return [];
            try { return [X509CertificateLoader.LoadCertificate(body)]; }
            catch (CryptographicException) { }
            var cms = new SignedCms();
            cms.Decode(body);
            var certificates = cms.Certificates;
            if (certificates.Count == 0 || certificates.Count > maxCertificates)
            {
                foreach (var c in certificates) c.Dispose();
                return [];
            }
            return [.. certificates];
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or FormatException)
        {
            return [];
        }
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    /// <summary>Connects only to an address the rule allows: the name is resolved here and each address checked before
    /// the connection is made to it.</summary>
    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
        foreach (var address in addresses)
        {
            if (!Allowed(address)) continue;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("No address the download may connect to.");
    }

    public void Dispose()
    {
        _check?.Dispose();
        _http.Dispose();
        foreach (var c in _owned) c.Dispose();
        _owned.Clear();
        _fetched.Clear();
    }
}
