using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HomeFocus.Core.Sync;

/// <summary>Encrypts secrets at rest for the current Windows user (DPAPI).</summary>
public static class SecretProtector
{
    private static readonly byte[] Entropy = "HomeFocus.PhoneSync.v1"u8.ToArray();

    public static byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
    public static byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
}

/// <summary>
/// The self-signed TLS certificate of the sync endpoint. The phone pins its SHA-256 fingerprint (from the QR),
/// so no certificate authority is involved. Stored as a PKCS#12 blob protected with DPAPI.
/// </summary>
public static class SyncCertificate
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeFocus", "sync-cert.bin");

    public static X509Certificate2 LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var cert = Import(SecretProtector.Unprotect(File.ReadAllBytes(path)));
                if (cert.NotAfter > DateTime.Now.AddDays(30)) return cert;
                cert.Dispose();
            }
            catch (CryptographicException) { /* unreadable (other user, corrupt): make a new one */ }
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=HomeFocus phone sync", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server auth
        using var created = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var pfx = created.Export(X509ContentType.Pkcs12);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, SecretProtector.Protect(pfx));
        return Import(pfx);
    }

    // Schannel needs the private key in a key container, so the PKCS#12 blob is imported (not ephemeral).
    private static X509Certificate2 Import(byte[] pfx) => X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);

    /// <summary>SHA-256 of the certificate (DER), as the QR carries it.</summary>
    public static byte[] Fingerprint(X509Certificate2 cert) => SHA256.HashData(cert.RawData);
}

/// <summary>One pairing offer shown as a QR code: valid for a few minutes, for a few attempts, for one phone.</summary>
public sealed class PairingOffer : IDisposable
{
    public const int MaxAttempts = 5;

    internal PairingOffer(TimeSpan ttl)
    {
        Code = RandomNumberGenerator.GetBytes(16);
        Key = PayloadCrypto.NewKeyPair();
        PcPublic = PayloadCrypto.PublicKey(Key);
        ExpiresUtc = DateTime.UtcNow + ttl;
    }

    /// <summary>The one-time code: the HKDF salt of the pairing key. It travels only in the QR, never over the network.</summary>
    public byte[] Code { get; }
    public byte[] PcPublic { get; }
    public DateTime ExpiresUtc { get; }
    internal ECDiffieHellman Key { get; }
    internal int Attempts { get; set; }
    internal bool Used { get; set; }

    public bool IsOpen => !Used && Attempts < MaxAttempts && DateTime.UtcNow < ExpiresUtc;

    /// <summary>homefocus://pair?v=1&amp;h=ip1,ip2&amp;p=port&amp;fp=…&amp;c=…&amp;k=…&amp;n=…</summary>
    public string QrUri(IEnumerable<IPAddress> hosts, int port, byte[] fingerprint, string pcName) =>
        "homefocus://pair?v=1" +
        "&h=" + string.Join(',', hosts.Select(h => h.ToString())) +
        "&p=" + port +
        "&fp=" + PayloadCrypto.ToBase64Url(fingerprint) +
        "&c=" + PayloadCrypto.ToBase64Url(Code) +
        "&k=" + PayloadCrypto.ToBase64Url(PcPublic) +
        "&n=" + Uri.EscapeDataString(pcName.Length > 64 ? pcName[..64] : pcName);

    public void Dispose() => Key.Dispose();
}

public enum PairResult { Ok, NoOffer, BadRequest, WrongProof }

/// <summary>Holds the pairing offer currently shown (at most one) and checks phones against it.</summary>
public sealed class PairingManager
{
    private readonly object _gate = new();
    private PairingOffer? _offer;

    /// <summary>Opens a new offer; an older one stops working.</summary>
    public PairingOffer Open(TimeSpan? ttl = null)
    {
        lock (_gate)
        {
            _offer?.Dispose();
            _offer = new PairingOffer(ttl ?? TimeSpan.FromMinutes(5));
            return _offer;
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            _offer?.Dispose();
            _offer = null;
        }
    }

    public bool HasOpenOffer { get { lock (_gate) return _offer?.IsOpen == true; } }

    /// <summary>
    /// Checks a phone's pairing request. On success returns the pairing key and the PC's confirmation,
    /// and the offer is used up. Every failed proof counts against the offer.
    /// </summary>
    public PairResult TryPair(byte[] phonePublic, string deviceId, byte[] phoneConfirm, out byte[] key, out byte[] pcConfirm)
    {
        key = pcConfirm = [];
        lock (_gate)
        {
            if (_offer is not { IsOpen: true } offer) return PairResult.NoOffer;
            byte[] shared;
            try { shared = PayloadCrypto.SharedSecret(offer.Key, phonePublic); }
            catch (CryptographicException) { offer.Attempts++; return PairResult.BadRequest; }
            var k = PayloadCrypto.PairingKey(shared, offer.Code, offer.PcPublic, phonePublic, deviceId);
            CryptographicOperations.ZeroMemory(shared);
            if (!PayloadCrypto.FixedEquals(PayloadCrypto.PhoneConfirm(k), phoneConfirm))
            {
                offer.Attempts++;
                CryptographicOperations.ZeroMemory(k);
                return PairResult.WrongProof;
            }
            offer.Used = true;
            key = k;
            pcConfirm = PayloadCrypto.PcConfirm(k);
            return PairResult.Ok;
        }
    }
}

public static class LanAddresses
{
    /// <summary>
    /// IPv4 addresses of this PC on private networks (what the QR offers to the phone). Adapters with a default
    /// gateway come first: those are the real LAN / Wi-Fi, the others are mostly virtual (Hyper-V, VPN, WSL).
    /// </summary>
    public static List<IPAddress> Private() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel)
            .Select(n => n.GetIPProperties())
            .OrderByDescending(p => p.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses.Select(a => a.Address))
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && IsPrivate(a) && !IPAddress.IsLoopback(a)
                        && !(a.GetAddressBytes() is [169, 254, ..]))
            .Distinct().ToList();

    /// <summary>Loopback, RFC 1918, link-local, or IPv6 unique-local / link-local: the only sources the sync endpoint answers.</summary>
    public static bool IsPrivate(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return true;
        var b = a.GetAddressBytes();
        if (a.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
            return (b[0] & 0xFE) == 0xFC || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80);
        return false;
    }
}
