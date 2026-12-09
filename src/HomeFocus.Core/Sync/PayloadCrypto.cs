using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HomeFocus.Core.Sync;

/// <summary>
/// The payload encryption of the phone sync protocol (see docs/protocol.md), on top of TLS.
/// P-256 ECDH agrees a key while pairing, HKDF-SHA256 derives one key per direction from it,
/// and every body is sealed with AES-256-GCM, its header bound to it as associated data.
/// </summary>
public static class PayloadCrypto
{
    public const byte Version = 1;
    public const int KeySize = 32, NonceSize = 12, TagSize = 16, PublicKeySize = 65, ConfirmSize = 32;
    private const int HeaderSize = 1 + 8 + NonceSize;

    private static readonly byte[] PairInfo = "homefocus-pair-v1"u8.ToArray();
    private static readonly byte[] RekeyInfo = "homefocus-rekey-v1"u8.ToArray();
    private static readonly byte[] PhoneToPcInfo = "homefocus-c2s-v1"u8.ToArray();
    private static readonly byte[] PcToPhoneInfo = "homefocus-s2c-v1"u8.ToArray();
    private static readonly byte[] ConfirmPhone = "confirm-c"u8.ToArray();
    private static readonly byte[] ConfirmPc = "confirm-s"u8.ToArray();

    /// <summary>A new P-256 key pair for one key agreement.</summary>
    public static ECDiffieHellman NewKeyPair() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The public key as an uncompressed point: 0x04 ‖ X ‖ Y (65 bytes).</summary>
    public static byte[] PublicKey(ECDiffieHellman key)
    {
        var q = key.ExportParameters(false).Q;
        var b = new byte[PublicKeySize];
        b[0] = 4;
        q.X!.CopyTo(b, 1);
        q.Y!.CopyTo(b, 33);
        return b;
    }

    /// <summary>The ECDH shared secret (the X coordinate, 32 bytes) with a peer's uncompressed public key.</summary>
    /// <exception cref="CryptographicException">The peer's key is malformed or not on the curve.</exception>
    public static byte[] SharedSecret(ECDiffieHellman mine, ReadOnlySpan<byte> peerPublic)
    {
        if (peerPublic.Length != PublicKeySize || peerPublic[0] != 4) throw new CryptographicException("Bad public key.");
        ECDiffieHellman peer;
        try
        {
            peer = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = peerPublic[1..33].ToArray(), Y = peerPublic[33..].ToArray() },
            }); // the import validates that the point is on the curve
        }
        catch (PlatformNotSupportedException ex)
        {
            // Windows (CNG) reports a point off the curve this way
            throw new CryptographicException("Bad public key.", ex);
        }
        using (peer) return mine.DeriveRawSecretAgreement(peer.PublicKey);
    }

    /// <summary>
    /// The pairing key: HKDF(ikm = ECDH secret, salt = the one-time code from the QR,
    /// info = "homefocus-pair-v1" ‖ PC public ‖ phone public ‖ device id).
    /// </summary>
    public static byte[] PairingKey(ReadOnlySpan<byte> shared, ReadOnlySpan<byte> code, ReadOnlySpan<byte> pcPublic,
        ReadOnlySpan<byte> phonePublic, string deviceId) =>
        Hkdf(shared, code, Concat(PairInfo, pcPublic, phonePublic, Encoding.UTF8.GetBytes(deviceId)));

    /// <summary>The next key after a key exchange: HKDF(ikm = new ECDH secret, salt = current key, info = "homefocus-rekey-v1" ‖ PC public ‖ phone public).</summary>
    public static byte[] NextKey(ReadOnlySpan<byte> shared, ReadOnlySpan<byte> currentKey, ReadOnlySpan<byte> pcPublic, ReadOnlySpan<byte> phonePublic) =>
        Hkdf(shared, currentKey, Concat(RekeyInfo, pcPublic, phonePublic));

    /// <summary>The phone's proof that it knows the key: HMAC-SHA256(key, "confirm-c").</summary>
    public static byte[] PhoneConfirm(ReadOnlySpan<byte> key) => HMACSHA256.HashData(key, ConfirmPhone);

    /// <summary>The PC's proof that it knows the key: HMAC-SHA256(key, "confirm-s").</summary>
    public static byte[] PcConfirm(ReadOnlySpan<byte> key) => HMACSHA256.HashData(key, ConfirmPc);

    public static bool FixedEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => CryptographicOperations.FixedTimeEquals(a, b);

    /// <summary>The key a direction is sealed with; requests and responses never share a key.</summary>
    public static byte[] DirectionKey(ReadOnlySpan<byte> key, bool phoneToPc)
    {
        var o = new byte[KeySize];
        HKDF.Expand(HashAlgorithmName.SHA256, key, o, phoneToPc ? PhoneToPcInfo : PcToPhoneInfo);
        return o;
    }

    private static byte[] Hkdf(ReadOnlySpan<byte> ikm, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> info)
    {
        var o = new byte[KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, o, salt, info);
        return o;
    }

    /// <summary>
    /// Seals a body: version(1) ‖ seq(8, big-endian) ‖ nonce(12) ‖ ciphertext ‖ tag(16).
    /// The associated data binds it to the device, the HTTP method and the path.
    /// </summary>
    public static byte[] Seal(ReadOnlySpan<byte> directionKey, ulong seq, string deviceId, string method, string path, ReadOnlySpan<byte> plaintext) =>
        SealWithNonce(directionKey, RandomNumberGenerator.GetBytes(NonceSize), seq, deviceId, method, path, plaintext);

    /// <summary><see cref="Seal"/> with a given nonce: only for test vectors; a nonce must never repeat under one key.</summary>
    public static byte[] SealWithNonce(ReadOnlySpan<byte> directionKey, ReadOnlySpan<byte> nonce, ulong seq, string deviceId, string method,
        string path, ReadOnlySpan<byte> plaintext)
    {
        if (nonce.Length != NonceSize) throw new ArgumentException("Bad nonce size.", nameof(nonce));
        var output = new byte[HeaderSize + plaintext.Length + TagSize];
        output[0] = Version;
        BinaryPrimitives.WriteUInt64BigEndian(output.AsSpan(1, 8), seq);
        nonce.CopyTo(output.AsSpan(9, NonceSize));
        using var gcm = new AesGcm(directionKey, TagSize);
        gcm.Encrypt(nonce, plaintext, output.AsSpan(HeaderSize, plaintext.Length), output.AsSpan(HeaderSize + plaintext.Length),
            Aad(seq, deviceId, method, path));
        return output;
    }

    /// <summary>The sequence number of a sealed body, read before it is opened (it is authenticated by <see cref="TryOpen"/>).</summary>
    public static bool TryPeekSeq(ReadOnlySpan<byte> sealedBody, out ulong seq)
    {
        seq = 0;
        if (sealedBody.Length < HeaderSize + TagSize || sealedBody[0] != Version) return false;
        seq = BinaryPrimitives.ReadUInt64BigEndian(sealedBody[1..9]);
        return true;
    }

    /// <summary>Opens a sealed body; false when it is malformed, was changed, or was sealed with another key or for another request.</summary>
    public static bool TryOpen(ReadOnlySpan<byte> directionKey, ReadOnlySpan<byte> sealedBody, string deviceId, string method, string path,
        out ulong seq, out byte[] plaintext)
    {
        plaintext = [];
        if (!TryPeekSeq(sealedBody, out seq)) return false;
        var length = sealedBody.Length - HeaderSize - TagSize;
        var output = new byte[length];
        try
        {
            using var gcm = new AesGcm(directionKey, TagSize);
            gcm.Decrypt(sealedBody.Slice(9, NonceSize), sealedBody.Slice(HeaderSize, length), sealedBody[(HeaderSize + length)..], output,
                Aad(seq, deviceId, method, path));
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
        plaintext = output;
        return true;
    }

    /// <summary>version ‖ seq(8, big-endian) ‖ device id ‖ 0 ‖ method ‖ 0 ‖ path (UTF-8).</summary>
    private static byte[] Aad(ulong seq, string deviceId, string method, string path)
    {
        var head = new byte[9];
        head[0] = Version;
        BinaryPrimitives.WriteUInt64BigEndian(head.AsSpan(1), seq);
        return Concat(head, Encoding.UTF8.GetBytes(deviceId), [0], Encoding.UTF8.GetBytes(method), [0], Encoding.UTF8.GetBytes(path));
    }

    private static byte[] Concat(params ReadOnlySpan<byte[]> parts)
    {
        var size = 0;
        foreach (var p in parts) size += p.Length;
        var b = new byte[size];
        var o = 0;
        foreach (var p in parts) { p.CopyTo(b, o); o += p.Length; }
        return b;
    }

    private static byte[] Concat(byte[] a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d = default)
    {
        var r = new byte[a.Length + b.Length + c.Length + d.Length];
        a.CopyTo(r, 0);
        b.CopyTo(r.AsSpan(a.Length));
        c.CopyTo(r.AsSpan(a.Length + b.Length));
        d.CopyTo(r.AsSpan(a.Length + b.Length + c.Length));
        return r;
    }

    public static string ToBase64Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool TryFromBase64Url(string? s, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(s) || s.Length > 4096) return false;
        var t = s.Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        try { bytes = Convert.FromBase64String(t); return true; }
        catch (FormatException) { return false; }
    }
}
