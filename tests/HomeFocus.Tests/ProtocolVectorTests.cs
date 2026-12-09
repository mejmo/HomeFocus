using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeFocus.Core.Sync;

namespace HomeFocus.Tests;

/// <summary>
/// docs/protocol-vectors.json: fixed inputs and the bytes they must produce. The Android app checks the same file,
/// so both sides agree byte for byte. Set HOMEFOCUS_WRITE_VECTORS=1 to regenerate it after a deliberate change.
/// </summary>
public sealed class ProtocolVectorTests
{
    private static string VectorsPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HomeFocus.sln"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "docs", "protocol-vectors.json");
    }

    private static ECDiffieHellman FromPrivate(string hex)
    {
        // derive the public point with ECDsa (same curve), then load both into ECDH
        using var dsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = Convert.FromHexString(hex) });
        return ECDiffieHellman.Create(dsa.ExportParameters(true));
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private static JsonObject Compute()
    {
        const string pcPriv = "c9afa9d845ba75166b5c215767b1d6934e50c3db36e89b127b8a622b120f6721";
        const string phonePriv = "519b423d715f8b581f4fa8ee59f4771a5b44c8130b4e3eacca54a56dda72b464";
        const string pc2Priv = "0f56db78ca460b055c500064824bed999a25aaf48ebb519ac201537b85479813";
        const string phone2Priv = "e283871239837e13b95f789e6e1af63bf61c918c992e62bca040d64cad1fc2ef";
        var code = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
        const string deviceId = "phone-0123456789abcdef";
        var nonce = Convert.FromHexString("a0a1a2a3a4a5a6a7a8a9aaab");
        var nonce2 = Convert.FromHexString("b0b1b2b3b4b5b6b7b8b9babb");
        const string request = """{"records":[{"id":"r1","app":"com.whatsapp","name":"WhatsApp","start":1765270000000,"end":1765270420000}]}""";
        const string response = """{"accepted":1,"rejected":0,"maxEnd":1765270420000,"serverTime":1765270500000}""";

        using var pc = FromPrivate(pcPriv);
        using var phone = FromPrivate(phonePriv);
        var pcPub = PayloadCrypto.PublicKey(pc);
        var phonePub = PayloadCrypto.PublicKey(phone);
        var shared = PayloadCrypto.SharedSecret(pc, phonePub);
        Assert.Equal(shared, PayloadCrypto.SharedSecret(phone, pcPub));
        var key = PayloadCrypto.PairingKey(shared, code, pcPub, phonePub, deviceId);
        var up = PayloadCrypto.DirectionKey(key, true);
        var down = PayloadCrypto.DirectionKey(key, false);

        using var pc2 = FromPrivate(pc2Priv);
        using var phone2 = FromPrivate(phone2Priv);
        var pc2Pub = PayloadCrypto.PublicKey(pc2);
        var phone2Pub = PayloadCrypto.PublicKey(phone2);
        var shared2 = PayloadCrypto.SharedSecret(pc2, phone2Pub);

        return new JsonObject
        {
            ["note"] = "All binary values are lowercase hex. See docs/protocol.md.",
            ["pairing"] = new JsonObject
            {
                ["pcPrivate"] = pcPriv, ["pcPublic"] = Hex(pcPub),
                ["phonePrivate"] = phonePriv, ["phonePublic"] = Hex(phonePub),
                ["code"] = Hex(code), ["deviceId"] = deviceId,
                ["sharedSecret"] = Hex(shared), ["pairingKey"] = Hex(key),
                ["phoneConfirm"] = Hex(PayloadCrypto.PhoneConfirm(key)), ["pcConfirm"] = Hex(PayloadCrypto.PcConfirm(key)),
                ["keyPhoneToPc"] = Hex(up), ["keyPcToPhone"] = Hex(down),
            },
            ["request"] = new JsonObject
            {
                ["seq"] = 1, ["method"] = "POST", ["path"] = "/v1/sync", ["nonce"] = Hex(nonce), ["plaintext"] = request,
                ["sealed"] = Hex(PayloadCrypto.SealWithNonce(up, nonce, 1, deviceId, "POST", "/v1/sync", Encoding.UTF8.GetBytes(request))),
            },
            ["response"] = new JsonObject
            {
                ["seq"] = 1, ["method"] = "POST", ["path"] = "/v1/sync", ["nonce"] = Hex(nonce2), ["plaintext"] = response,
                ["sealed"] = Hex(PayloadCrypto.SealWithNonce(down, nonce2, 1, deviceId, "POST", "/v1/sync", Encoding.UTF8.GetBytes(response))),
            },
            ["rekey"] = new JsonObject
            {
                ["currentKey"] = Hex(key),
                ["pcPrivate"] = pc2Priv, ["pcPublic"] = Hex(pc2Pub),
                ["phonePrivate"] = phone2Priv, ["phonePublic"] = Hex(phone2Pub),
                ["sharedSecret"] = Hex(shared2),
                ["nextKey"] = Hex(PayloadCrypto.NextKey(shared2, key, pc2Pub, phone2Pub)),
            },
        };
    }

    [Fact]
    public void Implementation_matches_the_published_vectors()
    {
        var computed = Compute();
        var path = VectorsPath();
        if (Environment.GetEnvironmentVariable("HOMEFOCUS_WRITE_VECTORS") == "1")
            File.WriteAllText(path, computed.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        var published = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.True(JsonNode.DeepEquals(computed, published), "docs/protocol-vectors.json does not match the implementation.");
    }

    [Fact]
    public void Published_request_opens_with_the_published_key()
    {
        var v = JsonNode.Parse(File.ReadAllText(VectorsPath()))!;
        var up = Convert.FromHexString((string)v["pairing"]!["keyPhoneToPc"]!);
        var sealedBody = Convert.FromHexString((string)v["request"]!["sealed"]!);
        Assert.True(PayloadCrypto.TryOpen(up, sealedBody, (string)v["pairing"]!["deviceId"]!, "POST", "/v1/sync", out var seq, out var plain));
        Assert.Equal(1UL, seq);
        Assert.Equal((string)v["request"]!["plaintext"]!, Encoding.UTF8.GetString(plain));
    }
}
