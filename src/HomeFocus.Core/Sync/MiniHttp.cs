using System.Text;

namespace HomeFocus.Core.Sync;

public sealed record MiniRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body);

/// <summary>Thrown for a request that is answered with an error status and then closed.</summary>
public sealed class MiniHttpException(int status) : Exception($"HTTP {status}")
{
    public int Status { get; } = status;
}

/// <summary>
/// The small subset of HTTP/1.1 the sync endpoint speaks: one request per connection, bodies only with
/// Content-Length (no chunked encoding), strict size limits. Public for tests.
/// </summary>
public static class MiniHttp
{
    public const int MaxHeaderBytes = 8 * 1024;
    public const int MaxHeaders = 32;
    public const int MaxBody = 2 * 1024 * 1024;

    public static async Task<MiniRequest> ReadAsync(Stream stream, CancellationToken ct)
    {
        var buf = new byte[MaxHeaderBytes];
        var len = 0;
        int end;
        while ((end = HeaderEnd(buf, len)) < 0)
        {
            if (len == buf.Length) throw new MiniHttpException(431);
            var n = await stream.ReadAsync(buf.AsMemory(len), ct);
            if (n == 0) throw new MiniHttpException(400);
            len += n;
        }
        var head = Encoding.ASCII.GetString(buf, 0, end);
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length != 3 || parts[2] != "HTTP/1.1" || parts[0].Length is 0 or > 8 || !parts[1].StartsWith('/') || parts[1].Length > 256)
            throw new MiniHttpException(400);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var i = line.IndexOf(':');
            if (i <= 0 || headers.Count >= MaxHeaders) throw new MiniHttpException(400);
            var name = line[..i].Trim();
            if (name.Any(ch => ch <= ' ' || ch >= 127) || headers.ContainsKey(name)) throw new MiniHttpException(400);
            headers[name] = line[(i + 1)..].Trim();
        }
        if (headers.ContainsKey("transfer-encoding")) throw new MiniHttpException(501);

        var length = 0;
        if (headers.TryGetValue("content-length", out var cl))
        {
            if (!int.TryParse(cl, System.Globalization.NumberStyles.None, null, out length)) throw new MiniHttpException(400);
            if (length > MaxBody) throw new MiniHttpException(413);
        }
        var body = new byte[length];
        var have = Math.Min(len - (end + 4), length);
        Array.Copy(buf, end + 4, body, 0, have);
        while (have < length)
        {
            var n = await stream.ReadAsync(body.AsMemory(have), ct);
            if (n == 0) throw new MiniHttpException(400);
            have += n;
        }
        var path = parts[1];
        var q = path.IndexOf('?');
        if (q >= 0) path = path[..q];
        return new MiniRequest(parts[0], path, headers, body);
    }

    public static async Task WriteAsync(Stream stream, int status, string contentType, byte[] body, CancellationToken ct)
    {
        var head = $"HTTP/1.1 {status} {Reason(status)}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\n" +
                   "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static int HeaderEnd(byte[] b, int len)
    {
        for (var i = 0; i + 3 < len; i++)
            if (b[i] == '\r' && b[i + 1] == '\n' && b[i + 2] == '\r' && b[i + 3] == '\n') return i;
        return -1;
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found",
        405 => "Method Not Allowed", 409 => "Conflict", 413 => "Payload Too Large", 429 => "Too Many Requests",
        431 => "Request Header Fields Too Large", 501 => "Not Implemented", _ => "Error",
    };
}
