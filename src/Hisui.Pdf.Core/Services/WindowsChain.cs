using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// A certificate chain built by the Windows chain engine with only <c>CERT_CHAIN_DISABLE_AIA</c>: no issuer certificate
/// is retrieved from an address a certificate names, while automatic root update (the trusted roots Microsoft
/// distributes) stays on. .NET cannot ask for that: <see cref="X509ChainPolicy.DisableCertificateDownloads"/> turns off
/// every network retrieval, root update included. Otherwise built as <see cref="X509Chain.Build"/> builds it on Windows
/// (no revocation check, the default chain engine of the current user, the extra certificates in a memory store, the
/// application policy as the requested usage, the base chain policy with no flags for the verdict), so the verdict and
/// the status read on the result are the same.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsChain
{
    private const uint CERT_CHAIN_DISABLE_AIA = 0x00002000;
    private const uint USAGE_MATCH_TYPE_AND = 0;
    private const uint X509_ASN_ENCODING = 0x1, PKCS_7_ASN_ENCODING = 0x10000;
    private const uint CERT_STORE_ADD_ALWAYS = 4;
    private static readonly IntPtr CERT_STORE_PROV_MEMORY = 2;
    private static readonly IntPtr CERT_CHAIN_POLICY_BASE = 1;

    /// <summary>
    /// Builds the chain of <paramref name="certificate"/>, with <paramref name="extra"/> as candidate issuers (never
    /// trusted for being there), at <paramref name="verificationTime"/> (null: now), requiring
    /// <paramref name="applicationPolicy"/> (an extended key usage OID) when given. Returns whether the chain is
    /// trusted; <paramref name="chain"/> (the caller disposes it) holds its elements and status.
    /// </summary>
    public static unsafe bool Build(X509Certificate2 certificate, X509Certificate2Collection extra, DateTime? verificationTime,
        string? applicationPolicy, out X509Chain chain)
    {
        var store = IntPtr.Zero;
        var context = IntPtr.Zero;
        var oid = IntPtr.Zero;
        try
        {
            if (extra.Count > 0)
            {
                store = CertOpenStore(CERT_STORE_PROV_MEMORY, X509_ASN_ENCODING | PKCS_7_ASN_ENCODING, IntPtr.Zero, 0, IntPtr.Zero);
                if (store == IntPtr.Zero) throw Failure();
                foreach (var c in extra)
                    if (!CertAddCertificateContextToStore(store, c.Handle, CERT_STORE_ADD_ALWAYS, IntPtr.Zero))
                        throw Failure();
            }
            var para = new CERT_CHAIN_PARA { cbSize = (uint)sizeof(CERT_CHAIN_PARA) };
            IntPtr usage = default;
            if (applicationPolicy is not null)
            {
                oid = Marshal.StringToHGlobalAnsi(applicationPolicy);
                usage = oid;
                para.RequestedUsage.dwType = USAGE_MATCH_TYPE_AND;
                para.RequestedUsage.Usage.cUsageIdentifier = 1;
                para.RequestedUsage.Usage.rgpszUsageIdentifier = (IntPtr)(&usage);
            }
            var time = (verificationTime ?? DateTime.Now).ToFileTime();
            if (!CertGetCertificateChain(IntPtr.Zero, certificate.Handle, &time, store, &para, CERT_CHAIN_DISABLE_AIA, IntPtr.Zero, out context))
                throw Failure();

            var policy = new CERT_CHAIN_POLICY_PARA { cbSize = (uint)sizeof(CERT_CHAIN_POLICY_PARA) };
            var status = new CERT_CHAIN_POLICY_STATUS { cbSize = (uint)sizeof(CERT_CHAIN_POLICY_STATUS) };
            if (!CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_BASE, context, &policy, &status))
                throw Failure();
            chain = new X509Chain(context); // duplicates the context
            return status.dwError == 0;
        }
        finally
        {
            if (context != IntPtr.Zero) CertFreeCertificateChain(context);
            if (store != IntPtr.Zero) CertCloseStore(store, 0);
            if (oid != IntPtr.Zero) Marshal.FreeHGlobal(oid);
        }
    }

    /// <summary>A failed call, as the cryptographic error the signature check reports as its problem.</summary>
    private static System.Security.Cryptography.CryptographicException Failure()
    {
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        return new System.Security.Cryptography.CryptographicException(error.Message, error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CERT_ENHKEY_USAGE
    {
        public uint cUsageIdentifier;
        public IntPtr rgpszUsageIdentifier;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CERT_USAGE_MATCH
    {
        public uint dwType;
        public CERT_ENHKEY_USAGE Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CERT_CHAIN_PARA
    {
        public uint cbSize;
        public CERT_USAGE_MATCH RequestedUsage;
        public CERT_USAGE_MATCH RequestedIssuancePolicy;
        public uint dwUrlRetrievalTimeout;
        public int fCheckRevocationFreshnessTime;
        public uint dwRevocationFreshnessTime;
        public IntPtr pftCacheResync;
        public IntPtr pStrongSignPara;
        public uint dwStrongSignFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CERT_CHAIN_POLICY_PARA
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr pvExtraPolicyPara;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CERT_CHAIN_POLICY_STATUS
    {
        public uint cbSize;
        public uint dwError;
        public int lChainIndex;
        public int lElementIndex;
        public IntPtr pvExtraPolicyStatus;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern unsafe bool CertGetCertificateChain(IntPtr hChainEngine, IntPtr pCertContext, long* pTime, IntPtr hAdditionalStore,
        CERT_CHAIN_PARA* pChainPara, uint dwFlags, IntPtr pvReserved, out IntPtr ppChainContext);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern unsafe bool CertVerifyCertificateChainPolicy(IntPtr pszPolicyOID, IntPtr pChainContext, CERT_CHAIN_POLICY_PARA* pPolicyPara,
        CERT_CHAIN_POLICY_STATUS* pPolicyStatus);

    [DllImport("crypt32.dll")]
    private static extern void CertFreeCertificateChain(IntPtr pChainContext);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern IntPtr CertOpenStore(IntPtr lpszStoreProvider, uint dwEncodingType, IntPtr hCryptProv, uint dwFlags, IntPtr pvPara);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CertAddCertificateContextToStore(IntPtr hCertStore, IntPtr pCertContext, uint dwAddDisposition, IntPtr ppStoreContext);

    [DllImport("crypt32.dll")]
    private static extern bool CertCloseStore(IntPtr hCertStore, uint dwFlags);
}
