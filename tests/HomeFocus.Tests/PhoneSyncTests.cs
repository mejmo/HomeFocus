using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeFocus.Core.Data;
using HomeFocus.Core.Sync;

namespace HomeFocus.Tests;

public sealed class PayloadCryptoTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void Seal_and_open_round_trip()
    {
        var k = PayloadCrypto.DirectionKey(Key, true);
        var sealedBody = PayloadCrypto.Seal(k, 7, "dev1234567890abcd", "POST", "/v1/sync", "hello"u8);
        Assert.True(PayloadCrypto.TryOpen(k, sealedBody, "dev1234567890abcd", "POST", "/v1/sync", out var seq, out var plain));
        Assert.Equal(7UL, seq);
        Assert.Equal("hello", Encoding.UTF8.GetString(plain));
    }

    [Theory]
    [InlineData("other-device-0000", "POST", "/v1/sync")]
    [InlineData("dev1234567890abcd", "DELETE", "/v1/sync")]
    [InlineData("dev1234567890abcd", "POST", "/v1/rekey")]
    public void Associated_data_binds_device_method_and_path(string device, string method, string path)
    {
        var k = PayloadCrypto.DirectionKey(Key, true);
        var sealedBody = PayloadCrypto.Seal(k, 1, "dev1234567890abcd", "POST", "/v1/sync", "x"u8);
        Assert.False(PayloadCrypto.TryOpen(k, sealedBody, device, method, path, out _, out _));
    }

    [Fact]
    public void Any_changed_byte_is_rejected()
    {
        var k = PayloadCrypto.DirectionKey(Key, true);
        var sealedBody = PayloadCrypto.Seal(k, 1, "d", "POST", "/v1/sync", "payload"u8);
        for (var i = 0; i < sealedBody.Length; i++)
        {
            var copy = (byte[])sealedBody.Clone();
            copy[i] ^= 0x01;
            Assert.False(PayloadCrypto.TryOpen(k, copy, "d", "POST", "/v1/sync", out _, out _));
        }
    }

    [Fact]
    public void Directions_use_different_keys()
    {
        var up = PayloadCrypto.DirectionKey(Key, true);
        var down = PayloadCrypto.DirectionKey(Key, false);
        Assert.NotEqual(up, down);
        var sealedBody = PayloadCrypto.Seal(up, 1, "d", "POST", "/v1/sync", "x"u8);
        Assert.False(PayloadCrypto.TryOpen(down, sealedBody, "d", "POST", "/v1/sync", out _, out _));
    }

    [Fact]
    public void Both_sides_derive_the_same_pairing_key()
    {
        using var pc = PayloadCrypto.NewKeyPair();
        using var phone = PayloadCrypto.NewKeyPair();
        var code = RandomNumberGenerator.GetBytes(16);
        var pcPub = PayloadCrypto.PublicKey(pc);
        var phonePub = PayloadCrypto.PublicKey(phone);
        var a = PayloadCrypto.PairingKey(PayloadCrypto.SharedSecret(pc, phonePub), code, pcPub, phonePub, "device-abcdefgh01");
        var b = PayloadCrypto.PairingKey(PayloadCrypto.SharedSecret(phone, pcPub), code, pcPub, phonePub, "device-abcdefgh01");
        Assert.Equal(a, b);
        var other = PayloadCrypto.PairingKey(PayloadCrypto.SharedSecret(phone, pcPub), RandomNumberGenerator.GetBytes(16), pcPub, phonePub, "device-abcdefgh01");
        Assert.NotEqual(a, other);
    }

    [Fact]
    public void Point_not_on_the_curve_is_refused()
    {
        using var pc = PayloadCrypto.NewKeyPair();
        var bad = new byte[65];
        bad[0] = 4;
        bad[1] = 1;
        bad[64] = 1;
        Assert.ThrowsAny<CryptographicException>(() => PayloadCrypto.SharedSecret(pc, bad));
    }
}

public sealed class PairingManagerTests
{
    private static (byte[] Pub, byte[] Confirm) Phone(PairingOffer offer, string deviceId, byte[]? code = null)
    {
        using var phone = PayloadCrypto.NewKeyPair();
        var pub = PayloadCrypto.PublicKey(phone);
        var key = PayloadCrypto.PairingKey(PayloadCrypto.SharedSecret(phone, offer.PcPublic), code ?? offer.Code, offer.PcPublic, pub, deviceId);
        return (pub, PayloadCrypto.PhoneConfirm(key));
    }

    [Fact]
    public void Pairs_once_with_the_right_code()
    {
        var m = new PairingManager();
        var offer = m.Open();
        var (pub, confirm) = Phone(offer, "phone-0000000001");
        Assert.Equal(PairResult.Ok, m.TryPair(pub, "phone-0000000001", confirm, out var key, out var pcConfirm));
        Assert.Equal(PayloadCrypto.PcConfirm(key), pcConfirm);
        Assert.Equal(PairResult.NoOffer, m.TryPair(pub, "phone-0000000001", confirm, out _, out _));
    }

    [Fact]
    public void Wrong_code_counts_and_closes_the_offer()
    {
        var m = new PairingManager();
        var offer = m.Open();
        for (var i = 0; i < PairingOffer.MaxAttempts; i++)
        {
            var (pub, confirm) = Phone(offer, "phone-0000000001", RandomNumberGenerator.GetBytes(16));
            Assert.Equal(PairResult.WrongProof, m.TryPair(pub, "phone-0000000001", confirm, out _, out _));
        }
        var (okPub, okConfirm) = Phone(offer, "phone-0000000001");
        Assert.Equal(PairResult.NoOffer, m.TryPair(okPub, "phone-0000000001", okConfirm, out _, out _));
    }

    [Fact]
    public void Expired_offer_does_not_pair()
    {
        var m = new PairingManager();
        var offer = m.Open(TimeSpan.FromMilliseconds(-1));
        var (pub, confirm) = Phone(offer, "phone-0000000001");
        Assert.Equal(PairResult.NoOffer, m.TryPair(pub, "phone-0000000001", confirm, out _, out _));
    }

    [Fact]
    public void Proof_is_bound_to_the_device_id()
    {
        var m = new PairingManager();
        var offer = m.Open();
        var (pub, confirm) = Phone(offer, "phone-0000000001");
        Assert.Equal(PairResult.WrongProof, m.TryPair(pub, "phone-0000000002", confirm, out _, out _));
    }

    [Fact]
    public void Qr_uri_carries_everything_the_phone_needs()
    {
        var m = new PairingManager();
        var offer = m.Open();
        var uri = offer.QrUri([IPAddress.Parse("192.168.1.10"), IPAddress.Parse("10.0.0.5")], 47616, new byte[32], "Moje PC & spol");
        Assert.StartsWith("homefocus://pair?v=1&h=192.168.1.10,10.0.0.5&p=47616&fp=", uri);
        Assert.Contains("&c=" + PayloadCrypto.ToBase64Url(offer.Code), uri);
        Assert.Contains("&k=" + PayloadCrypto.ToBase64Url(offer.PcPublic), uri);
        Assert.EndsWith("&n=Moje%20PC%20%26%20spol", uri);
    }
}

public sealed class SyncHelpersTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.0.10", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("::1", true)]
    [InlineData("fd12::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("2001:db8::1", false)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    public void Only_private_sources_are_answered(string ip, bool expected) =>
        Assert.Equal(expected, LanAddresses.IsPrivate(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("com.instagram.android", true)]
    [InlineData("org.telegram.messenger", true)]
    [InlineData("instagram", false)]
    [InlineData("com..x", false)]
    [InlineData("1com.x", false)]
    [InlineData("com.x/../y", false)]
    [InlineData("devenv.exe", true)] // shaped like a package; harmless, it is stored as the phone's app
    public void Package_names_are_checked(string app, bool expected) => Assert.Equal(expected, PhoneSyncServer.ValidPackage(app));

    [Fact]
    public void Clean_text_drops_control_and_bidi_characters()
    {
        Assert.Equal("abc", PhoneSyncServer.CleanText("a‮b\u0000c\n", 50));
        Assert.Equal("ab", PhoneSyncServer.CleanText("  abcdef ", 2));
        Assert.Equal("", PhoneSyncServer.CleanText(null, 5));
    }

    private static Task<MiniRequest> Read(string raw) => MiniHttp.ReadAsync(new MemoryStream(Encoding.ASCII.GetBytes(raw)), CancellationToken.None);

    [Fact]
    public async Task Mini_http_reads_a_request()
    {
        var r = await Read("POST /v1/sync?x=1 HTTP/1.1\r\nHost: a\r\nX-HF-Device: abc\r\nContent-Length: 5\r\n\r\nhello");
        Assert.Equal("POST", r.Method);
        Assert.Equal("/v1/sync", r.Path);
        Assert.Equal("abc", r.Headers["x-hf-device"]);
        Assert.Equal("hello", Encoding.ASCII.GetString(r.Body));
    }

    [Theory]
    [InlineData("POST /v1/sync HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n", 501)]
    [InlineData("POST /v1/sync HTTP/1.1\r\nContent-Length: 99999999\r\n\r\n", 413)]
    [InlineData("POST /v1/sync HTTP/1.1\r\nContent-Length: -1\r\n\r\n", 400)]
    [InlineData("POST /v1/sync HTTP/1.1\r\nContent-Length: 1\r\nContent-Length: 1\r\n\r\nx", 400)]
    [InlineData("POST /v1/sync HTTP/1.0\r\n\r\n", 400)]
    [InlineData("POST v1/sync HTTP/1.1\r\n\r\n", 400)]
    [InlineData("POST /v1/sync HTTP/1.1\r\nContent-Length: 10\r\n\r\nshort", 400)]
    public async Task Mini_http_refuses_bad_requests(string raw, int status)
    {
        var ex = await Assert.ThrowsAsync<MiniHttpException>(() => Read(raw));
        Assert.Equal(status, ex.Status);
    }

    [Fact]
    public async Task Mini_http_limits_header_size()
    {
        var ex = await Assert.ThrowsAsync<MiniHttpException>(() => Read("GET / HTTP/1.1\r\nX: " + new string('a', 9000) + "\r\n\r\n"));
        Assert.Equal(431, ex.Status);
    }
}

/// <summary>The whole protocol over TLS on loopback, with a phone written against docs/protocol.md.</summary>
public sealed class PhoneSyncServerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"homefocus-sync-{Guid.NewGuid():N}");
    private readonly Database _db;
    private readonly DeviceStore _devices;
    private readonly ActivityStore _activities;
    private readonly PairingManager _pairing = new();
    private readonly PhoneSyncServer _server;
    private readonly byte[] _fingerprint;
    private readonly System.Security.Cryptography.X509Certificates.X509Certificate2 _cert;

    public PhoneSyncServerTests()
    {
        Directory.CreateDirectory(_dir);
        _db = new Database(Path.Combine(_dir, "data.db"));
        _db.Initialize();
        _devices = new DeviceStore(_db);
        _activities = new ActivityStore(_db);
        _cert = SyncCertificate.LoadOrCreate(Path.Combine(_dir, "cert.bin"));
        _fingerprint = SyncCertificate.Fingerprint(_cert);
        _server = new PhoneSyncServer(_cert, _devices, _activities, _pairing, "Test PC", port: 0);
        _server.Start();
        Assert.True(_server.IsListening);
    }

    private sealed class FakePhone(PhoneSyncServerTests t, string deviceId) : IDisposable
    {
        public readonly string DeviceId = deviceId;
        public byte[] Key = [];
        public ulong Seq;
        private readonly HttpClient _http = new(new SocketsHttpHandler
        {
            SslOptions = { RemoteCertificateValidationCallback = (_, cert, _, _) =>
                cert is not null && SHA256.HashData(cert.GetRawCertData()).AsSpan().SequenceEqual(t._fingerprint) },
        }) { BaseAddress = new Uri($"https://127.0.0.1:{t._server.Port}") };

        public async Task<HttpStatusCode> Pair(PairingOffer offer, byte[]? code = null)
        {
            using var mine = PayloadCrypto.NewKeyPair();
            var pub = PayloadCrypto.PublicKey(mine);
            var key = PayloadCrypto.PairingKey(PayloadCrypto.SharedSecret(mine, offer.PcPublic), code ?? offer.Code, offer.PcPublic, pub, DeviceId);
            var body = JsonSerializer.Serialize(new { deviceId = DeviceId, name = "Pixel‮", pub = PayloadCrypto.ToBase64Url(pub),
                confirm = PayloadCrypto.ToBase64Url(PayloadCrypto.PhoneConfirm(key)) });
            using var res = await _http.PostAsync("/v1/pair", new StringContent(body, Encoding.UTF8, "application/json"));
            if (res.StatusCode != HttpStatusCode.OK) return res.StatusCode;
            var json = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
            Assert.Equal("Test PC", (string?)json["pcName"]);
            Assert.True(PayloadCrypto.TryFromBase64Url((string?)json["confirm"], out var pcConfirm));
            Assert.Equal(PayloadCrypto.PcConfirm(key), pcConfirm); // the PC proved it holds the same key
            Key = key;
            Seq = 0;
            return res.StatusCode;
        }

        public async Task<(HttpStatusCode Status, JsonNode? Body)> Call(HttpMethod method, string path, object payload,
            byte[]? key = null, ulong? seq = null, Func<byte[], byte[]>? tamper = null)
        {
            key ??= Key;
            var s = seq ?? ++Seq;
            var sealedBody = PayloadCrypto.Seal(PayloadCrypto.DirectionKey(key, true), s, DeviceId, method.Method, path,
                JsonSerializer.SerializeToUtf8Bytes(payload));
            if (tamper is not null) sealedBody = tamper(sealedBody);
            using var req = new HttpRequestMessage(method, path) { Content = new ByteArrayContent(sealedBody) };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.homefocus.sealed");
            req.Headers.Add("X-HF-Device", DeviceId);
            using var res = await _http.SendAsync(req);
            var bytes = await res.Content.ReadAsByteArrayAsync();
            if (res.StatusCode != HttpStatusCode.OK) return (res.StatusCode, null);
            Assert.True(PayloadCrypto.TryOpen(PayloadCrypto.DirectionKey(key, false), bytes, DeviceId, method.Method, path, out var rs, out var plain));
            Assert.Equal(s, rs);
            return (res.StatusCode, JsonNode.Parse(plain));
        }

        public static object Batch(params (string Id, string App, DateTime Start, DateTime End)[] records) => new
        {
            records = records.Select(r => new { id = r.Id, app = r.App, name = r.App, start = ActivityStore.ToMs(r.Start), end = ActivityStore.ToMs(r.End) }),
        };

        public void Dispose() => _http.Dispose();
    }

    private static DateTime Ago(int minutes) => DateTime.UtcNow.AddMinutes(-minutes);

    [Fact]
    public async Task Pair_sync_replay_rekey_unpair()
    {
        using var phone = new FakePhone(this, "phone-abcdef0123456789");
        Assert.Equal(HttpStatusCode.Forbidden, await phone.Pair(_pairing.Open(TimeSpan.FromMilliseconds(-1)))); // expired offer

        Assert.Equal(HttpStatusCode.OK, await phone.Pair(_pairing.Open()));
        var device = _devices.GetAll().Single(d => d.Id == phone.DeviceId);
        Assert.Equal("Pixel", device.Name); // bidi override dropped

        // sync, with one bad record among good ones
        var batch = FakePhone.Batch(("r1", "com.instagram.android", Ago(60), Ago(30)), ("r2", "com.whatsapp", Ago(20), Ago(10)),
            ("r3", "not a package", Ago(9), Ago(8)));
        var (status, body) = await phone.Call(HttpMethod.Post, "/v1/sync", batch);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, (int)body!["accepted"]!);
        Assert.Equal(1, (int)body["rejected"]!);
        Assert.Equal(2, _activities.Query(Ago(120), DateTime.UtcNow).Count(r => r.DeviceId == phone.DeviceId));
        Assert.NotNull(_devices.GetAll().Single(d => d.Id == phone.DeviceId).LastSyncUtc);

        // the same sequence number again: replay
        Assert.Equal(HttpStatusCode.Conflict, (await phone.Call(HttpMethod.Post, "/v1/sync", batch, seq: phone.Seq)).Status);
        // a changed byte: not authentic
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.Call(HttpMethod.Post, "/v1/sync", batch, tamper: b => { b[^1] ^= 1; return b; })).Status);

        // key exchange; the old key keeps working until the new one is used
        var oldKey = phone.Key;
        using var mine = PayloadCrypto.NewKeyPair();
        var myPub = PayloadCrypto.PublicKey(mine);
        var (rs, rb) = await phone.Call(HttpMethod.Post, "/v1/rekey", new { pub = PayloadCrypto.ToBase64Url(myPub) });
        Assert.Equal(HttpStatusCode.OK, rs);
        Assert.True(PayloadCrypto.TryFromBase64Url((string?)rb!["pub"], out var pcPub));
        var newKey = PayloadCrypto.NextKey(PayloadCrypto.SharedSecret(mine, pcPub), oldKey, pcPub, myPub);

        Assert.Equal(HttpStatusCode.OK, (await phone.Call(HttpMethod.Post, "/v1/sync", FakePhone.Batch(), key: oldKey)).Status);
        Assert.Equal(HttpStatusCode.OK, (await phone.Call(HttpMethod.Post, "/v1/sync", FakePhone.Batch(), key: newKey)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.Call(HttpMethod.Post, "/v1/sync", FakePhone.Batch(), key: oldKey)).Status);
        phone.Key = newKey;

        // unpair: the key stops working, the history stays
        Assert.Equal(HttpStatusCode.OK, (await phone.Call(HttpMethod.Delete, "/v1/device", new { })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.Call(HttpMethod.Post, "/v1/sync", FakePhone.Batch())).Status);
        Assert.True(_devices.GetAll().Single(d => d.Id == phone.DeviceId).Revoked);
        Assert.Equal(2, _activities.Query(Ago(120), DateTime.UtcNow).Count(r => r.DeviceId == phone.DeviceId));
    }

    [Fact]
    public async Task Wrong_code_does_not_pair()
    {
        using var phone = new FakePhone(this, "phone-abcdef0123456789");
        Assert.Equal(HttpStatusCode.Unauthorized, await phone.Pair(_pairing.Open(), RandomNumberGenerator.GetBytes(16)));
        Assert.DoesNotContain(_devices.GetAll(), d => d.Id == phone.DeviceId);
    }

    [Fact]
    public async Task Public_key_off_the_curve_gets_an_answer_not_a_dropped_connection()
    {
        _pairing.Open();
        using var http = new HttpClient(new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } })
            { BaseAddress = new Uri($"https://127.0.0.1:{_server.Port}") };
        var bad = new byte[65];
        bad[0] = 4;
        bad[64] = 7;
        var body = JsonSerializer.Serialize(new { deviceId = "phone-abcdef0123456789", name = "x", pub = PayloadCrypto.ToBase64Url(bad),
            confirm = PayloadCrypto.ToBase64Url(new byte[32]) });
        using var res = await http.PostAsync("/v1/pair", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Pc_id_cannot_be_taken_over()
    {
        var pcId = new SettingsStore(_db).DeviceId();
        using var phone = new FakePhone(this, pcId);
        Assert.Equal(HttpStatusCode.BadRequest, await phone.Pair(_pairing.Open()));
    }

    [Fact]
    public async Task Unknown_device_and_paths_are_refused()
    {
        using var stranger = new FakePhone(this, "phone-stranger-00000") { Key = RandomNumberGenerator.GetBytes(32) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.Call(HttpMethod.Post, "/v1/sync", FakePhone.Batch())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Call(HttpMethod.Post, "/v1/other", new { })).Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await stranger.Call(HttpMethod.Get, "/v1/sync", new { })).Status);
    }

    [Fact]
    public async Task Records_out_of_range_are_rejected()
    {
        using var phone = new FakePhone(this, "phone-abcdef0123456789");
        await phone.Pair(_pairing.Open());
        var (_, body) = await phone.Call(HttpMethod.Post, "/v1/sync", FakePhone.Batch(
            ("future", "com.x.y", DateTime.UtcNow.AddMinutes(10), DateTime.UtcNow.AddMinutes(20)),
            ("old", "com.x.y", DateTime.UtcNow.AddDays(-100), DateTime.UtcNow.AddDays(-100).AddMinutes(5)),
            ("long", "com.x.y", Ago(60 * 30), Ago(60)),
            ("backwards", "com.x.y", Ago(5), Ago(10)),
            ("bad id!", "com.x.y", Ago(10), Ago(5)),
            ("ok", "com.x.y", Ago(10), Ago(5))));
        Assert.Equal(1, (int)body!["accepted"]!);
        Assert.Equal(5, (int)body["rejected"]!);
    }

    public void Dispose()
    {
        _server.Dispose();
        _pairing.Close();
        _cert.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
