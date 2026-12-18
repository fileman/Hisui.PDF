using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// Issue #78: verifying a document never contacts a server the file names (the issuer addresses, AIA caIssuers, of its
/// certificates); the issuer certificates are downloaded only by the explicit one-shot check
/// (<see cref="CertificateRetrieval.DownloadIssuers"/>), by the app itself, within strict limits, kept in memory for that
/// check only. Every server here is a loopback listener that counts raw connections, under a path unique to the run, so
/// neither the Windows chain engine nor its URL cache can answer for it.
/// </summary>
public class PdfSignatureIssuerDownloadTests
{
    private const string Sha256Oid = "2.16.840.1.101.3.4.2.1";

    /// <summary>The app's one-shot fetcher with the issue's limits, but allowed to reach the loopback test server (the
    /// production rule refuses loopback: see <see cref="ProductionRule_RefusesLoopback_AndConnectsNowhere"/>).</summary>
    private static IssuerFetcher TestFetcher(IssuerFetchLimits? limits = null) => new(limits ?? IssuerFetchLimits.Default, allowLoopback: true);

    private static PdfSignatureService Service(Func<IssuerFetcher>? fetcher = null) =>
        new(new HttpClient()) { IssuerFetcherFactory = fetcher ?? (() => TestFetcher()) };

    // ── Test PKI: root (untrusted here) → intermediates → signer, each naming its issuer's address ──

    private sealed record Pki(X509Certificate2 Root, X509Certificate2[] Intermediates, X509Certificate2 Signer)
    {
        /// <summary>Certificate c{depth}: c0 the root, then the intermediates, top down.</summary>
        public X509Certificate2 At(int depth) => depth == 0 ? Root : Intermediates[depth - 1];
    }

    private static X509Certificate2 Make(string name, X509Certificate2? issuer, bool ca, IEnumerable<string>? issuerUrls,
        string? eku = null, DateTimeOffset? notAfter = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={name}, O=Hisui Test", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, ca));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(ca ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign
            : X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        if (issuer is not null) req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, true, false));
        if (issuerUrls?.Any() == true) req.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, issuerUrls));
        if (eku is not null) req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(eku)], true));
        var from = DateTimeOffset.Now.AddDays(-2);
        // Each certificate ends before its issuer does.
        var to = notAfter ?? (issuer is null ? DateTimeOffset.Now.AddYears(2) : new DateTimeOffset(issuer.NotAfter).AddMinutes(-1));
        X509Certificate2 made;
        if (issuer is null) made = req.CreateSelfSigned(from, to);
        else
        {
            var serial = RandomNumberGenerator.GetBytes(9);
            serial[0] = (byte)(serial[0] % 0x7F + 1);
            using var plain = req.Create(issuer, from, to, serial);
            made = plain.CopyWithPrivateKey(key);
        }
        using (made) return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
    }

    /// <summary>A chain with <paramref name="levels"/> intermediates; c{k} is served at "c{k}.cer" and each certificate
    /// names its issuer's address there (the root names none). <paramref name="signerUrls"/>: the signer's issuer
    /// addresses instead of its issuer's.</summary>
    private static Pki MakePki(LoopbackServer server, int levels = 1, string[]? signerUrls = null)
    {
        var root = Make("Hisui Test Root", null, ca: true, null);
        var chain = new List<X509Certificate2>();
        var issuer = root;
        for (var k = 1; k <= levels; k++)
            chain.Add(issuer = Make($"Hisui Test CA {k}", issuer, ca: true, [server.Url($"c{k - 1}.cer")]));
        var signer = Make("Ada Lovelace", issuer, ca: false, signerUrls ?? [server.Url($"c{levels}.cer")]);
        return new Pki(root, [.. chain], signer);
    }

    /// <summary>Serves the PKI's certificates as DER at "c{k}.cer".</summary>
    private static Func<string, LoopbackServer.Reply> Serving(LoopbackServer server, Pki pki, int levels = 1) => path =>
    {
        for (var k = 0; k <= levels; k++)
            if (path == server.PathOf($"c{k}.cer")) return LoopbackServer.Reply.Ok(pki.At(k).RawData);
        return LoopbackServer.Reply.NotFound;
    };

    /// <summary>A one-page document with an approval signature by <paramref name="signer"/>, its CMS carrying the
    /// signer's certificate only (no chain); <paramref name="onto"/>: appended to that document instead.</summary>
    private static byte[] SignedBy(X509Certificate2 signer, byte[]? onto = null) =>
        PdfSignatureServiceLtvTests.AppendSigned(onto ?? PdfFixtureBuilder.Create(1), data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            cms.ComputeSignature(new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            });
            return cms.Encode();
        });

    private static bool Partial(SignatureInfo s) => s.ChainStatus.HasFlag(X509ChainStatusFlags.PartialChain);

    // ── Without the command: zero connections, a "not trusted" verdict and the offer ──

    [Fact]
    public async Task EveryCheckButTheCommand_ConnectsNowhere_AndSaysNotTrusted()
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server);
        server.Handler = Serving(server, pki);
        var pdf = SignedBy(pki.Signer);
        var sut = Service();

        var verified = Assert.Single(await sut.VerifyAsync(pdf));
        var offline = Assert.Single(await sut.VerifyWithRetrievalAsync(pdf, CertificateRetrieval.None));
        var rootUpdate = Assert.Single(await sut.VerifyWithRetrievalAsync(pdf, CertificateRetrieval.RootUpdate));
        var summary = await sut.SummarizeAsync(pdf);
        _ = await sut.CheckSigningAsync(pdf, certify: false);
        _ = await sut.CheckSigningAsync(pdf, certify: true);

        Assert.Equal(0, server.Connections);
        Assert.NotNull(summary);
        foreach (var s in new[] { verified, offline, rootUpdate })
        {
            Assert.True(s.IntegrityOk, s.Problem);
            // A partial chain that names an issuer address is "not trusted", never "not checked".
            Assert.False(s.CertificateTrusted);
            Assert.False(s.CertificateNotChecked);
            Assert.True(Partial(s), s.ChainStatus.ToString());
            Assert.True(s.IssuerCertificatesNotDownloaded);
        }
        Assert.Equal(SignatureState.CertificateNotTrusted, summary.State);
    }

    /// <summary>The other chain checks inside the libraries a verification uses (the CMS signature check, the time-stamp
    /// token checks of a signature time-stamp and of a document time-stamp) build no chain that downloads: time-stamp
    /// authorities naming their issuer's address are checked without any connection.</summary>
    [Fact]
    public async Task TimeStampAuthorities_NamingIssuerAddresses_AreCheckedWithoutConnecting()
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server);
        server.Handler = Serving(server, pki);
        var tsa = Make("Hisui Test TSA", pki.Intermediates[0], ca: false, [server.Url("c1.cer")], eku: "1.3.6.1.5.5.7.3.8");
        var stamped = PdfSignatureServiceLtvTests.AppendSigned(PdfFixtureBuilder.Create(1), data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            cms.ComputeSignature(new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, pki.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            });
            var si = cms.SignerInfos[0];
            var token = PdfSignatureServiceLtvTests.TimeStampToken(SHA256.HashData(si.GetSignature()), tsa);
            si.AddUnsignedAttribute(new AsnEncodedData("1.2.840.113549.1.9.16.2.14", token));
            return cms.Encode();
        });
        var pdf = PdfSignatureServiceLtvTests.AppendSigned(stamped,
            data => PdfSignatureServiceLtvTests.TimeStampToken(SHA256.HashData(data), tsa), documentTimeStamp: true);

        var checks = await Service().VerifyAsync(pdf);
        _ = await Service().SummarizeAsync(pdf);

        Assert.Equal(0, server.Connections);
        Assert.Equal(2, checks.Count);
        var signature = checks.Single(c => !c.IsDocumentTimeStamp);
        var stamp = checks.Single(c => c.IsDocumentTimeStamp);
        Assert.True(signature.HasTimestamp, signature.Problem);
        Assert.True(stamp.IntegrityOk, stamp.Problem);
        Assert.True(Partial(stamp) && stamp.IssuerCertificatesNotDownloaded);
    }

    [Fact]
    public async Task ChainCompleteFromTheFile_OffersNoDownload()
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server);
        var pdf = PdfSignatureServiceLtvTests.AppendSigned(PdfFixtureBuilder.Create(1), data =>
        {
            var cms = new SignedCms(new ContentInfo(data), detached: true);
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, pki.Signer)
            {
                DigestAlgorithm = new Oid(Sha256Oid),
                IncludeOption = X509IncludeOption.EndCertOnly,
            };
            signer.Certificates.Add(pki.Intermediates[0]);
            signer.Certificates.Add(pki.Root);
            cms.ComputeSignature(signer);
            return cms.Encode();
        });

        var s = Assert.Single(await Service().VerifyAsync(pdf));

        Assert.Equal(0, server.Connections);
        Assert.False(Partial(s), s.ChainStatus.ToString());
        Assert.False(s.IssuerCertificatesNotDownloaded);
        Assert.False(s.CertificateTrusted); // its root is not one this computer trusts
    }

    // ── The command: one strict fetch, for that check only ──

    [Fact]
    public async Task DownloadIssuers_FetchesTheChainOnce_AndNothingOutlivesTheCheck()
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server);
        server.Handler = Serving(server, pki);
        var pdf = SignedBy(pki.Signer);
        var sut = Service();

        var downloaded = Assert.Single(await sut.VerifyWithRetrievalAsync(pdf, CertificateRetrieval.DownloadIssuers));

        Assert.Equal([server.PathOf("c1.cer"), server.PathOf("c0.cer")], server.Requests);
        Assert.False(Partial(downloaded), downloaded.ChainStatus + " " + downloaded.Problem);
        Assert.True(downloaded.ChainStatus.HasFlag(X509ChainStatusFlags.UntrustedRoot), downloaded.ChainStatus.ToString());
        // A downloaded root is never trusted for being downloaded: trust needs a root this computer trusts.
        Assert.False(downloaded.CertificateTrusted);
        Assert.False(downloaded.CertificateNotChecked);
        Assert.False(downloaded.IssuerCertificatesNotDownloaded);

        // Nothing fetched is kept: the next ordinary check is partial again and connects nowhere…
        var after = Assert.Single(await sut.VerifyAsync(pdf));
        Assert.True(Partial(after), after.ChainStatus.ToString());
        Assert.True(after.IssuerCertificatesNotDownloaded);
        Assert.Equal(2, server.Connections);
        // …and the command asked again downloads again.
        _ = await sut.VerifyWithRetrievalAsync(pdf, CertificateRetrieval.DownloadIssuers);
        Assert.Equal(4, server.Requests.Count);
        Assert.True(Partial(Assert.Single(await sut.VerifyWithRetrievalAsync(pdf, CertificateRetrieval.None))));
        Assert.Equal(4, server.Connections);
    }

    [Fact]
    public async Task ProductionRule_RefusesLoopback_AndConnectsNowhere()
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server);
        server.Handler = Serving(server, pki);
        var pdf = SignedBy(pki.Signer);
        // The service's own fetcher: the production rule.
        var s = Assert.Single(await new PdfSignatureService(new HttpClient()).VerifyWithRetrievalAsync(pdf, CertificateRetrieval.DownloadIssuers));

        Assert.Equal(0, server.Connections);
        Assert.True(Partial(s));
        Assert.False(s.CertificateTrusted);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.10.20.30", true)]
    [InlineData("::1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("0.1.2.3", true)]
    [InlineData("::", true)]
    [InlineData("169.254.169.254", true)] // cloud metadata services live here
    [InlineData("fe80::1", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("239.255.255.250", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:169.254.1.1", true)]
    [InlineData("::127.0.0.1", true)]
    [InlineData("64:ff9b::7f00:1", true)] // NAT64 of 127.0.0.1
    [InlineData("64:ff9b::a9fe:a9fe", true)] // NAT64 of 169.254.169.254
    [InlineData("2002:7f00:1::", true)] // 6to4 of 127.0.0.1
    [InlineData("2002:a9fe:a9fe::1", true)] // 6to4 of 169.254.169.254
    [InlineData("fec0::1", true)] // deprecated site-local
    [InlineData("64:ff9b::c0a8:10a", false)] // NAT64 of 192.168.1.10
    [InlineData("64:ff9b::5db8:d822", false)] // NAT64 of 93.184.216.34
    [InlineData("2002:c0a8:10a::1", false)] // 6to4 of 192.168.1.10
    [InlineData("10.0.0.1", false)] // company certificate authorities are reachable
    [InlineData("172.16.5.4", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("93.184.216.34", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("::ffff:192.168.1.10", false)]
    public void ProductionRule_RefusesTheseAddressClasses(string address, bool refused) =>
        Assert.Equal(refused, IssuerFetcher.IsRefused(IPAddress.Parse(address)));

    [Fact]
    public void Limits_AreTheOnesTheIssueSets()
    {
        var l = IssuerFetchLimits.Default;
        Assert.Equal(2, l.MaxRedirects);
        Assert.Equal(TimeSpan.FromSeconds(5), l.ConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), l.PerAddressTimeout);
        Assert.Equal(TimeSpan.FromSeconds(20), l.PerCheckTimeout);
        Assert.Equal(64 * 1024, l.MaxResponseBytes);
        Assert.Equal(8, l.MaxAddresses);
        Assert.Equal(4, l.MaxIssuerLevels);
    }

    // ── Addresses that are never requested, in either mode ──

    [Theory]
    [InlineData("ldap")]
    [InlineData("ldaps")]
    [InlineData("ftp")]
    [InlineData("file")]
    [InlineData("credentials")]
    public async Task OnlyPlainWebAddresses_AreEverRequested(string kind)
    {
        using var server = new LoopbackServer();
        var url = kind switch
        {
            "file" => $"file://127.0.0.1:{server.Port}{server.Prefix}/c1.cer",
            "credentials" => $"http://user:secret@127.0.0.1:{server.Port}{server.Prefix}/c1.cer",
            _ => server.Url("c1.cer", kind),
        };
        var pki = MakePki(server, signerUrls: [url]);
        server.Handler = Serving(server, pki);
        var pdf = SignedBy(pki.Signer);
        var sut = Service();

        var ordinary = Assert.Single(await sut.VerifyAsync(pdf));
        var downloaded = Assert.Single(await sut.VerifyWithRetrievalAsync(pdf, CertificateRetrieval.DownloadIssuers));

        Assert.Equal(0, server.Connections);
        Assert.True(Partial(ordinary) && Partial(downloaded));
        // Nothing the command could fetch: no offer.
        Assert.False(ordinary.IssuerCertificatesNotDownloaded);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task Redirects_AtMostTwo_EachChecked(int hops, bool fetched)
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server, signerUrls: [server.Url("r0")]);
        server.Handler = path =>
        {
            for (var i = 0; i < hops; i++)
                if (path == server.PathOf($"r{i}")) return LoopbackServer.Reply.Redirect(i + 1 < hops ? server.Url($"r{i + 1}") : server.Url("c1.cer"));
            return Serving(server, pki)(path);
        };
        var s = Assert.Single(await Service().VerifyWithRetrievalAsync(SignedBy(pki.Signer), CertificateRetrieval.DownloadIssuers));

        Assert.Equal(fetched, !Partial(s));
        Assert.DoesNotContain(server.PathOf($"r{hops}"), server.Requests);
        if (!fetched) Assert.DoesNotContain(server.PathOf("c1.cer"), server.Requests);
    }

    [Theory]
    [InlineData("ldap")]
    [InlineData("file")]
    public async Task Redirect_ToANonWebAddress_IsNotFollowed(string scheme)
    {
        using var server = new LoopbackServer();
        using var other = new LoopbackServer();
        var pki = MakePki(server, signerUrls: [server.Url("r0")]);
        server.Handler = path => path == server.PathOf("r0")
            ? LoopbackServer.Reply.Redirect(scheme == "file" ? $"file://127.0.0.1:{other.Port}/c1.cer" : other.Url("c1.cer", scheme))
            : LoopbackServer.Reply.NotFound;

        var s = Assert.Single(await Service().VerifyWithRetrievalAsync(SignedBy(pki.Signer), CertificateRetrieval.DownloadIssuers));

        Assert.True(Partial(s));
        Assert.Equal(1, server.Connections);
        Assert.Equal(0, other.Connections);
    }

    // ── Time, size and count limits ──

    [Fact]
    public async Task SlowServer_IsStoppedByThePerAddressTimeout()
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server);
        server.Handler = path => Serving(server, pki)(path) with { Delay = TimeSpan.FromSeconds(8) };
        var limits = IssuerFetchLimits.Default with { PerAddressTimeout = TimeSpan.FromMilliseconds(400) };

        var watch = Stopwatch.StartNew();
        var s = Assert.Single(await Service(() => TestFetcher(limits)).VerifyWithRetrievalAsync(SignedBy(pki.Signer), CertificateRetrieval.DownloadIssuers));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), watch.Elapsed.ToString());
        Assert.True(Partial(s));
    }

    [Fact]
    public async Task SlowServers_AreStoppedByThePerCheckTimeout()
    {
        using var server = new LoopbackServer();
        var urls = Enumerable.Range(0, 6).Select(i => server.Url($"slow{i}")).ToArray();
        var pki = MakePki(server, signerUrls: urls);
        server.Handler = _ => LoopbackServer.Reply.NotFound with { Delay = TimeSpan.FromSeconds(8) };
        var limits = IssuerFetchLimits.Default with { PerAddressTimeout = TimeSpan.FromMilliseconds(600), PerCheckTimeout = TimeSpan.FromMilliseconds(1000) };

        var watch = Stopwatch.StartNew();
        _ = await Service(() => TestFetcher(limits)).VerifyWithRetrievalAsync(SignedBy(pki.Signer), CertificateRetrieval.DownloadIssuers);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), watch.Elapsed.ToString());
        Assert.InRange(server.Connections, 1, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedResponse_IsRefused(bool declaresLength)
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server);
        var padded = pki.Intermediates[0].RawData.Concat(new byte[64 * 1024 + 1 - pki.Intermediates[0].RawData.Length]).ToArray();
        server.Handler = path => path == server.PathOf("c1.cer")
            ? new LoopbackServer.Reply(200, padded, ContentLength: declaresLength)
            : Serving(server, pki)(path);

        var s = Assert.Single(await Service().VerifyWithRetrievalAsync(SignedBy(pki.Signer), CertificateRetrieval.DownloadIssuers));

        Assert.True(Partial(s));
        Assert.DoesNotContain(server.PathOf("c0.cer"), server.Requests);
    }

    [Fact]
    public async Task AtMostEightAddresses_PerCheck_EachRequestedOnce()
    {
        using var server = new LoopbackServer();
        var urls = Enumerable.Range(0, 10).Select(i => server.Url($"missing{i}")).ToArray();
        var first = MakePki(server, signerUrls: urls);
        // A second signer naming the same addresses: one check asks each address once.
        var second = Make("Bea Bianchi", first.Intermediates[0], ca: false, urls);
        var pdf = SignedBy(second, SignedBy(first.Signer));

        var checks = await Service().VerifyWithRetrievalAsync(pdf, CertificateRetrieval.DownloadIssuers);

        Assert.Equal(2, checks.Count);
        Assert.Equal(8, server.Requests.Count);
        Assert.Equal(8, server.Requests.Distinct().Count());
    }

    [Fact]
    public async Task AtMostFourIssuerLevels()
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server, levels: 6);
        server.Handler = Serving(server, pki, levels: 6);

        var s = Assert.Single(await Service().VerifyWithRetrievalAsync(SignedBy(pki.Signer), CertificateRetrieval.DownloadIssuers));

        Assert.Equal(Enumerable.Range(3, 4).Reverse().Select(k => server.PathOf($"c{k}.cer")), server.Requests);
        Assert.True(Partial(s));
    }

    // ── Formats: DER, a PKCS#7 certificate bundle, a single PEM certificate ──

    [Theory]
    [InlineData("der", true)]
    [InlineData("pkcs7", true)]
    [InlineData("pem", true)]
    [InlineData("two pems", false)]
    [InlineData("garbage", false)]
    public async Task AcceptedFormats(string format, bool accepted)
    {
        using var server = new LoopbackServer();
        var pki = MakePki(server);
        var inter = pki.Intermediates[0];
        byte[] body = format switch
        {
            "der" => inter.RawData,
            "pkcs7" => new X509Certificate2Collection(inter).Export(X509ContentType.Pkcs7)!,
            "pem" => Encoding.ASCII.GetBytes(inter.ExportCertificatePem()),
            "two pems" => Encoding.ASCII.GetBytes(inter.ExportCertificatePem() + "\n" + pki.Root.ExportCertificatePem()),
            _ => RandomNumberGenerator.GetBytes(900),
        };
        server.Handler = path => path == server.PathOf("c1.cer") ? LoopbackServer.Reply.Ok(body) : LoopbackServer.Reply.NotFound;

        var s = Assert.Single(await Service().VerifyWithRetrievalAsync(SignedBy(pki.Signer), CertificateRetrieval.DownloadIssuers));

        // Fetched: the chain reaches the intermediate, whose own issuer (the root, not served) is then missing.
        Assert.Equal(accepted, s.ChainStatus.HasFlag(X509ChainStatusFlags.PartialChain) && server.Requests.Contains(server.PathOf("c0.cer")));
    }

    // ── The Windows chain built without AIA, as X509Chain.Build builds it ──

    public static TheoryData<string> ChainCases => new() { "self-signed", "partial", "untrusted root", "expired", "wrong usage", "trusted root" };

    [Theory]
    [MemberData(nameof(ChainCases))]
    public void WindowsChainWithoutAia_MatchesX509ChainBuild(string kind)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows chain engine only.");
        using var server = new LoopbackServer();
        X509Certificate2 cert;
        var extra = new X509Certificate2Collection();
        DateTime? time = null;
        string? usage = null;
        switch (kind)
        {
            case "self-signed":
                cert = Make("Lone Signer", null, ca: false, null);
                break;
            case "partial":
                cert = MakePki(server, signerUrls: []).Signer;
                break;
            case "untrusted root":
            {
                var pki = MakePki(server, signerUrls: []);
                cert = pki.Signer;
                extra.Add(pki.Intermediates[0]);
                extra.Add(pki.Root);
                break;
            }
            case "expired":
            {
                var pki = MakePki(server, signerUrls: []);
                cert = pki.Signer;
                extra.Add(pki.Intermediates[0]);
                extra.Add(pki.Root);
                time = DateTime.Now.AddYears(3);
                break;
            }
            case "wrong usage":
                cert = Make("Not A TSA", null, ca: false, null, eku: "1.3.6.1.5.5.7.3.4");
                usage = "1.3.6.1.5.5.7.3.8";
                break;
            default:
            {
                // A self-signed root this machine actually trusts: not every root in the store builds a trusted chain
                // (on GitHub's Windows runners the first one did not), so each candidate is checked offline first.
                using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                var root = store.Certificates.OfType<X509Certificate2>()
                    .Where(c => c.NotAfter > DateTime.Now.AddYears(1) && c.NotBefore < DateTime.Now && c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData))
                    .FirstOrDefault(c =>
                    {
                        using var probe = new X509Chain();
                        probe.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        probe.ChainPolicy.DisableCertificateDownloads = true;
                        return probe.Build(c);
                    });
                if (root is null) Assert.Skip("No trusted self-signed root in this machine's store.");
                cert = root;
                break;
            }
        }

        using var expected = new X509Chain();
        expected.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        expected.ChainPolicy.ExtraStore.AddRange(extra);
        if (time is { } t) expected.ChainPolicy.VerificationTime = t;
        if (usage is not null) expected.ChainPolicy.ApplicationPolicy.Add(new Oid(usage));
        var expectedTrusted = expected.Build(cert);

#pragma warning disable CA1416 // skipped above elsewhere than on Windows
        var trusted = WindowsChain.Build(cert, extra, time, usage, out var chain);
#pragma warning restore CA1416
        using (chain)
        {
            Assert.Equal(expectedTrusted, trusted);
            Assert.Equal(Flags(expected), Flags(chain));
            Assert.Equal(expected.ChainElements.Select(e => e.Certificate.Thumbprint), chain.ChainElements.Select(e => e.Certificate.Thumbprint));
            Assert.Equal(expected.ChainStatus.Select(s => s.StatusInformation.Trim()).Order(), chain.ChainStatus.Select(s => s.StatusInformation.Trim()).Order());
        }
        Assert.Equal(kind == "trusted root", trusted);
        Assert.Equal(0, server.Connections);

        static X509ChainStatusFlags Flags(X509Chain c) => c.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (f, s) => f | s.Status);
    }

    // ── The visible signature on a rotated page reads upright ──

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task VisibleSignature_OnARotatedPage_IsDrawnUpright(int rotate)
    {
        byte[] pdf;
        using (var doc = new PdfDocument())
        {
            var page = doc.AddPage();
            page.Width = PdfSharp.Drawing.XUnit.FromPoint(600);
            page.Height = PdfSharp.Drawing.XUnit.FromPoint(800);
            page.Rotate = rotate;
            using var ms = new MemoryStream();
            doc.Save(ms);
            pdf = ms.ToArray();
        }
        var rect = new PdfRect(0.1, 0.1, 0.6, 0.2); // a wide box as the page is seen
        var signed = await new PdfSignatureService(new HttpClient()).SignAsync(pdf,
            new SignRequest { Certificate = Make("Ada Lovelace", null, ca: false, null), Rect = rect });

        using var read = PdfReader.Open(new MemoryStream(signed), PdfDocumentOpenMode.Import);
        var widget = read.Pages[0].Elements.GetArray("/Annots")!.Elements
            .Select(e => e is PdfReference r ? r.Value : e).OfType<PdfDictionary>()
            .Single(d => d.Elements.GetName("/Subtype") == "/Widget");
        var raw = widget.Elements.GetRectangle("/Rect");
        var form = (PdfDictionary)((PdfReference)widget.Elements.GetDictionary("/AP")!.Elements["/N"]!).Value;
        var box = form.Elements.GetArray("/BBox")!.Elements.Select(Number).ToArray();
        var matrix = form.Elements.GetArray("/Matrix")?.Elements.Select(Number).ToArray();

        // The appearance is drawn in the page's seen orientation: as wide as the box is seen…
        var turned = rotate is 90 or 270;
        Assert.Equal(turned ? raw.Height : raw.Width, box[2] - box[0], 1);
        Assert.Equal(turned ? raw.Width : raw.Height, box[3] - box[1], 1);
        Assert.True(box[2] - box[0] > box[3] - box[1]);
        // …and turned back by the page's rotation, so it reads upright.
        double[] expected = rotate switch
        {
            90 => [0, 1, -1, 0, 0, 0],
            180 => [-1, 0, 0, -1, 0, 0],
            270 => [0, -1, 1, 0, 0, 0],
            _ => [1, 0, 0, 1, 0, 0],
        };
        Assert.Equal(expected, matrix ?? [1, 0, 0, 1, 0, 0]);
        Assert.True(Assert.Single(await new PdfSignatureService(new HttpClient()).VerifyWithRetrievalAsync(signed, CertificateRetrieval.None)).IntegrityOk);
    }

    private static double Number(PdfItem item) => item switch
    {
        PdfInteger i => i.Value,
        PdfReal r => r.Value,
        _ => throw new InvalidDataException(item.ToString()),
    };
}
