using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeFocus.Core.Data;

namespace HomeFocus.Core.Sync;

/// <summary>
/// The endpoint paired phones push their activity to, on the local network (docs/protocol.md).
/// TLS with a pinned self-signed certificate; on top of it every body except pairing is sealed with the
/// phone's own key (<see cref="PayloadCrypto"/>). Only private and loopback source addresses are answered,
/// failed attempts are rate-limited per address, and nothing is listening unless phone sync is on.
/// </summary>
public sealed partial class PhoneSyncServer : IDisposable
{
    public const int DefaultPort = 47616;
    public const int MaxRecords = 5000;
    private const int MaxConnections = 4;
    private const int MaxFailures = 20;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(15);
    private const string Sealed = "application/vnd.homefocus.sealed";
    private const string Json = "application/json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { MaxDepth = 8 };

    private readonly X509Certificate2 _cert;
    private readonly DeviceStore _devices;
    private readonly ActivityStore _activities;
    private readonly PairingManager _pairing;
    private readonly string _pcName;
    private readonly Func<DateTime> _utcNow;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<IPAddress, (int Count, DateTime Since)> _failures = new();
    private readonly int _requestedPort;
    private TcpListener? _listener;
    private int _connections;

    public PhoneSyncServer(X509Certificate2 cert, DeviceStore devices, ActivityStore activities, PairingManager pairing, string pcName,
        int port = DefaultPort, Func<DateTime>? utcNow = null)
    {
        _cert = cert;
        _devices = devices;
        _activities = activities;
        _pairing = pairing;
        _pcName = pcName;
        _requestedPort = port;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>The port actually listened on (useful with port 0 in tests).</summary>
    public int Port { get; private set; }

    public bool IsListening { get; private set; }

    /// <summary>Raised on a background thread: a phone paired (device id, name).</summary>
    public event Action<string, string>? Paired;

    /// <summary>Raised on a background thread: a phone sent a batch (device id, records stored).</summary>
    public event Action<string, int>? Synced;

    /// <summary>Raised on a background thread: a phone unpaired itself.</summary>
    public event Action<string>? Unpaired;

    public void Start()
    {
        try
        {
            var l = new TcpListener(IPAddress.IPv6Any, _requestedPort);
            l.Server.DualMode = true;
            l.Start();
            _listener = l;
            Port = ((IPEndPoint)l.LocalEndpoint).Port;
            IsListening = true;
            _ = AcceptLoop(_cts.Token);
        }
        catch (SocketException ex)
        {
            System.Diagnostics.Debug.WriteLine($"Phone sync could not listen on {_requestedPort}: {ex.Message}");
        }
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(ct); }
            catch { return; }
            var remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            if (!LanAddresses.IsPrivate(remote) || IsBlocked(remote))
            {
                client.Dispose();
                continue;
            }
            if (Interlocked.Increment(ref _connections) > MaxConnections)
            {
                Interlocked.Decrement(ref _connections);
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ConnectionTimeout);
                try { await Handle(client, remote, timeout.Token); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Phone sync connection: {ex.Message}"); }
                finally
                {
                    client.Dispose();
                    Interlocked.Decrement(ref _connections);
                }
            }, ct);
        }
    }

    private async Task Handle(TcpClient client, IPAddress remote, CancellationToken ct)
    {
        await using var ssl = new SslStream(client.GetStream(), false);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = _cert,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ClientCertificateRequired = false,
        }, ct);

        Response r;
        try
        {
            var req = await MiniHttp.ReadAsync(ssl, ct);
            r = Route(req);
        }
        catch (MiniHttpException ex)
        {
            r = Response.Error(ex.Status);
        }
        if (r.Status == 401) Fail(remote);
        await MiniHttp.WriteAsync(ssl, r.Status, r.ContentType, r.Body, ct);
    }

    private sealed record Response(int Status, string ContentType, byte[] Body)
    {
        public static Response Error(int status) => new(status, Json, Encoding.UTF8.GetBytes($$"""{"error":{{status}}}"""));
    }

    /// <summary>Handles one parsed request.</summary>
    private Response Route(MiniRequest req)
    {
        switch (req.Path)
        {
            case "/v1/pair":
                return req.Method == "POST" ? Pair(req) : Response.Error(405);
            case "/v1/sync":
            case "/v1/rekey":
                return req.Method == "POST" ? SealedCall(req) : Response.Error(405);
            case "/v1/device":
                return req.Method == "DELETE" ? SealedCall(req) : Response.Error(405);
            default:
                return Response.Error(404);
        }
    }

    // ---- pairing (not sealed: the key is being agreed; the proof is an HMAC under it) ----

    private sealed record PairRequest(string? DeviceId, string? Name, string? Pub, string? Confirm);

    private Response Pair(MiniRequest req)
    {
        var p = Parse<PairRequest>(req.Body);
        if (p is null || !ValidDeviceId(p.DeviceId) || !PayloadCrypto.TryFromBase64Url(p.Pub, out var pub)
            || !PayloadCrypto.TryFromBase64Url(p.Confirm, out var confirm) || pub.Length != PayloadCrypto.PublicKeySize
            || confirm.Length != PayloadCrypto.ConfirmSize)
            return Response.Error(400);

        switch (_pairing.TryPair(pub, p.DeviceId!, confirm, out var key, out var pcConfirm))
        {
            case PairResult.NoOffer: return Response.Error(403);
            case PairResult.Ok: break;
            default: return Response.Error(401);
        }
        var name = CleanText(p.Name, 64);
        if (name.Length == 0) name = "Android";
        try
        {
            if (!_devices.Pair(p.DeviceId!, name, key)) return Response.Error(400);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
        Paired?.Invoke(p.DeviceId!, name);
        return Ok(new { pcName = _pcName, confirm = PayloadCrypto.ToBase64Url(pcConfirm) });
    }

    // ---- sealed calls ----

    private Response SealedCall(MiniRequest req)
    {
        if (!req.Headers.TryGetValue("x-hf-device", out var deviceId) || !ValidDeviceId(deviceId)) return Response.Error(401);
        if (_devices.GetKeys(deviceId) is not { } keys) return Response.Error(401);

        byte[]? used = null;
        var withCurrent = false;
        ulong seq = 0;
        byte[] plain = [];
        foreach (var (k, current) in new[] { (keys.Current, true), (keys.Previous, false) })
        {
            if (k is null) continue;
            if (PayloadCrypto.TryOpen(PayloadCrypto.DirectionKey(k, true), req.Body, deviceId, req.Method, req.Path, out seq, out plain))
            {
                used = k;
                withCurrent = current;
                break;
            }
        }
        if (used is null) return Response.Error(401);
        if (!_devices.TryAdvanceSeq(deviceId, seq)) return Response.Error(409);
        if (withCurrent && keys.Previous is not null) _devices.DropPrevious(deviceId);

        object? result = req.Path switch
        {
            "/v1/sync" => Sync(deviceId, plain),
            "/v1/rekey" => Rekey(deviceId, plain, used, withCurrent),
            "/v1/device" => Unpair(deviceId),
            _ => null,
        };
        if (result is int status) return Response.Error(status);
        var body = JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions);
        return new Response(200, Sealed, PayloadCrypto.Seal(PayloadCrypto.DirectionKey(used, false), seq, deviceId, req.Method, req.Path, body));
    }

    private sealed record SyncRecord(string? Id, string? App, string? Name, long Start, long End);
    private sealed record SyncRequest(List<SyncRecord>? Records);

    private object Sync(string deviceId, byte[] plain)
    {
        var s = Parse<SyncRequest>(plain);
        if (s?.Records is null || s.Records.Count > MaxRecords) return 400;
        var now = _utcNow();
        var nowMs = ActivityStore.ToMs(now);
        var valid = new List<ActivityRecord>(s.Records.Count);
        foreach (var r in s.Records)
        {
            if (!ValidRecordId(r.Id) || !ValidPackage(r.App)) continue;
            if (r.End <= r.Start || r.End - r.Start > 24 * 3600_000L) continue;
            if (r.End > nowMs + 5 * 60_000L || r.Start < nowMs - 90L * 24 * 3600_000) continue;
            var name = CleanText(r.Name, 200);
            valid.Add(new ActivityRecord(r.Id!, deviceId, ActivityKind.App, r.App!, name.Length > 0 ? name : r.App!, null,
                ActivityStore.FromMs(r.Start), ActivityStore.FromMs(r.End)));
        }
        var stored = valid.Count > 0 ? _activities.ImportBatch(deviceId, valid) : 0;
        _devices.TouchSync(deviceId, now);
        Synced?.Invoke(deviceId, stored);
        return new
        {
            accepted = valid.Count,
            rejected = s.Records.Count - valid.Count,
            maxEnd = valid.Count > 0 ? valid.Max(v => ActivityStore.ToMs(v.EndUtc)) : 0,
            serverTime = nowMs,
        };
    }

    private sealed record RekeyRequest(string? Pub);

    private object Rekey(string deviceId, byte[] plain, byte[] usedKey, bool withCurrent)
    {
        var r = Parse<RekeyRequest>(plain);
        if (r is null || !PayloadCrypto.TryFromBase64Url(r.Pub, out var phonePub) || phonePub.Length != PayloadCrypto.PublicKeySize) return 400;
        using var mine = PayloadCrypto.NewKeyPair();
        var pcPub = PayloadCrypto.PublicKey(mine);
        byte[] shared;
        try { shared = PayloadCrypto.SharedSecret(mine, phonePub); }
        catch (CryptographicException) { return 400; }
        var next = PayloadCrypto.NextKey(shared, usedKey, pcPub, phonePub);
        _devices.Rekey(deviceId, next, withCurrent);
        CryptographicOperations.ZeroMemory(shared);
        CryptographicOperations.ZeroMemory(next);
        return new { pub = PayloadCrypto.ToBase64Url(pcPub) };
    }

    private object Unpair(string deviceId)
    {
        _devices.Revoke(deviceId);
        Unpaired?.Invoke(deviceId);
        return new { ok = true };
    }

    // ---- helpers ----

    private static Response Ok(object o) => new(200, Json, JsonSerializer.SerializeToUtf8Bytes(o, JsonOptions));

    private static T? Parse<T>(byte[] body) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(body, JsonOptions); }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{16,64}$")] private static partial Regex DeviceIdRx();
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")] private static partial Regex RecordIdRx();
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$")] private static partial Regex PackageRx();

    public static bool ValidDeviceId(string? s) => s is not null && DeviceIdRx().IsMatch(s);
    private static bool ValidRecordId(string? s) => s is not null && RecordIdRx().IsMatch(s);
    public static bool ValidPackage(string? s) => s is { Length: <= 255 } && PackageRx().IsMatch(s);

    /// <summary>Drops control and formatting characters (incl. bidi overrides), trims and shortens.</summary>
    public static string CleanText(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(Math.Min(s.Length, max));
        foreach (var ch in s)
        {
            var cat = char.GetUnicodeCategory(ch);
            if (cat is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator) continue;
            sb.Append(ch);
        }
        var t = sb.ToString().Trim();
        if (t.Length > max)
        {
            t = t[..max];
            if (char.IsHighSurrogate(t[^1])) t = t[..^1];
        }
        return t;
    }

    private void Fail(IPAddress ip)
    {
        var now = _utcNow();
        _failures.AddOrUpdate(ip, (1, now), (_, f) => now - f.Since > FailureWindow ? (1, now) : (f.Count + 1, f.Since));
    }

    private bool IsBlocked(IPAddress ip)
    {
        if (!_failures.TryGetValue(ip, out var f)) return false;
        if (_utcNow() - f.Since > FailureWindow)
        {
            _failures.TryRemove(ip, out _);
            return false;
        }
        return f.Count >= MaxFailures;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch (SocketException) { }
        IsListening = false;
    }
}
