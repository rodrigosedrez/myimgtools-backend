using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aplication.Caching;

public interface IRedisCacheService
{
    Task<bool> PingAsync(CancellationToken ct = default);
    Task<RedisStatusInfo> GetStatusAsync(CancellationToken ct = default);
    Task<string?> GetStringAsync(string key, CancellationToken ct = default);
    Task SetStringAsync(string key, string value, TimeSpan? ttl = null, CancellationToken ct = default);
    Task<T?> GetAsync<T>(string key, CancellationToken ct = default);
    Task SetAsync<T>(string key, T value, TimeSpan? ttl = null, CancellationToken ct = default);
    Task RemoveAsync(string key, CancellationToken ct = default);
    Task RemoveByPrefixAsync(string prefix, CancellationToken ct = default);
}

public sealed class RedisCacheService : IRedisCacheService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly RedisCacheOptions _options;

    public RedisCacheService(RedisCacheOptions options)
    {
        _options = options;
    }

    private string FullKey(string key) => $"{_options.KeyPrefix}{key}";

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled || string.IsNullOrWhiteSpace(_options.Host)) return false;
        try
        {
            var resp = await ExecuteCommandAsync(["PING"], ct);
            return string.Equals(resp.SimpleValue, "PONG", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<RedisStatusInfo> GetStatusAsync(CancellationToken ct = default)
    {
        var endpoint = $"{_options.Host}:{_options.Port}";
        if (!_options.Enabled || string.IsNullOrWhiteSpace(_options.Host))
            return new RedisStatusInfo(false, false, endpoint, null, null, "Redis desabilitado.");

        var sw = Stopwatch.StartNew();
        try
        {
            var ping = await ExecuteCommandAsync(["PING"], ct);
            sw.Stop();
            if (!string.Equals(ping.SimpleValue, "PONG", StringComparison.OrdinalIgnoreCase))
                return new RedisStatusInfo(true, false, endpoint, null, null, "Resposta inesperada ao PING.");

            var dbSize = await ExecuteCommandAsync(["DBSIZE"], ct);
            return new RedisStatusInfo(true, true, endpoint, Math.Round(sw.Elapsed.TotalMilliseconds, 2), dbSize.IntegerValue);
        }
        catch (Exception ex)
        {
            return new RedisStatusInfo(true, false, endpoint, null, null, ex.Message);
        }
    }

    public async Task<string?> GetStringAsync(string key, CancellationToken ct = default)
    {
        if (!_options.Enabled) return null;
        try
        {
            var resp = await ExecuteCommandAsync(["GET", FullKey(key)], ct);
            return resp.BulkValue;
        }
        catch
        {
            return null;
        }
    }

    public async Task SetStringAsync(string key, string value, TimeSpan? ttl = null, CancellationToken ct = default)
    {
        if (!_options.Enabled) return;
        try
        {
            var seconds = Math.Max(1, (int)(ttl ?? TimeSpan.FromSeconds(_options.DefaultTtlSeconds)).TotalSeconds);
            await ExecuteCommandAsync(["SET", FullKey(key), value, "EX", seconds.ToString()], ct);
        }
        catch
        {
            // Cache é best-effort: não derruba a API se o Redis estiver indisponível
        }
    }

    public async Task<T?> GetAsync<T>(string key, CancellationToken ct = default)
    {
        var raw = await GetStringAsync(key, ct);
        if (string.IsNullOrWhiteSpace(raw)) return default;

        try
        {
            return JsonSerializer.Deserialize<T>(raw, JsonOptions);
        }
        catch
        {
            return default;
        }
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan? ttl = null, CancellationToken ct = default)
    {
        var raw = JsonSerializer.Serialize(value, JsonOptions);
        await SetStringAsync(key, raw, ttl, ct);
    }

    public async Task RemoveAsync(string key, CancellationToken ct = default)
    {
        if (!_options.Enabled) return;
        try
        {
            await ExecuteCommandAsync(["DEL", FullKey(key)], ct);
        }
        catch { }
    }

    public async Task RemoveByPrefixAsync(string prefix, CancellationToken ct = default)
    {
        if (!_options.Enabled) return;
        try
        {
            var keysResp = await ExecuteCommandAsync(["KEYS", $"{FullKey(prefix)}*"], ct);
            if (keysResp.ArrayValues is { Count: > 0 })
            {
                var args = new List<string> { "DEL" };
                args.AddRange(keysResp.ArrayValues);
                await ExecuteCommandAsync(args, ct);
            }
        }
        catch { }
    }

    private sealed record RespResult(string? SimpleValue, string? BulkValue, long? IntegerValue, List<string>? ArrayValues);

    private async Task<RespResult> ExecuteCommandAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));

        using var client = new TcpClient();
        await client.ConnectAsync(_options.Host, _options.Port, cts.Token);
        await using var stream = client.GetStream();

        if (!string.IsNullOrWhiteSpace(_options.Password))
        {
            var authBytes = EncodeRespCommand(["AUTH", _options.Password]);
            await stream.WriteAsync(authBytes, cts.Token);
            await ReadRespAsync(stream, cts.Token);
        }

        var cmdBytes = EncodeRespCommand(args);
        await stream.WriteAsync(cmdBytes, cts.Token);
        await stream.FlushAsync(cts.Token);

        return await ReadRespAsync(stream, cts.Token);
    }

    public static byte[] EncodeRespCommand(IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        sb.Append('*').Append(args.Count).Append("\r\n");
        foreach (var arg in args)
        {
            var byteLen = Encoding.UTF8.GetByteCount(arg);
            sb.Append('$').Append(byteLen).Append("\r\n").Append(arg).Append("\r\n");
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static async Task<RespResult> ReadRespAsync(NetworkStream stream, CancellationToken ct)
    {
        var firstByte = await ReadSingleByteAsync(stream, ct);
        switch ((char)firstByte)
        {
            case '+':
                return new RespResult(await ReadLineAsync(stream, ct), null, null, null);
            case '-':
                var err = await ReadLineAsync(stream, ct);
                throw new InvalidOperationException($"Redis error: {err}");
            case ':':
                var numLine = await ReadLineAsync(stream, ct);
                return new RespResult(null, null, long.TryParse(numLine, out var n) ? n : 0, null);
            case '$':
                var lenLine = await ReadLineAsync(stream, ct);
                var len = int.Parse(lenLine);
                if (len < 0) return new RespResult(null, null, null, null);
                var buf = await ReadExactAsync(stream, len, ct);
                await ReadExactAsync(stream, 2, ct); // \r\n
                return new RespResult(null, Encoding.UTF8.GetString(buf), null, null);
            case '*':
                var countLine = await ReadLineAsync(stream, ct);
                var count = int.Parse(countLine);
                if (count < 0) return new RespResult(null, null, null, null);
                var items = new List<string>(count);
                for (var i = 0; i < count; i++)
                {
                    var item = await ReadRespAsync(stream, ct);
                    if (item.BulkValue is not null) items.Add(item.BulkValue);
                    else if (item.SimpleValue is not null) items.Add(item.SimpleValue);
                }
                return new RespResult(null, null, null, items);
            default:
                throw new InvalidOperationException($"Unexpected Redis RESP prefix: {(char)firstByte}");
        }
    }

    private static async Task<byte> ReadSingleByteAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[1];
        var read = await stream.ReadAsync(buf, ct);
        if (read == 0) throw new EndOfStreamException("Redis connection closed.");
        return buf[0];
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int length, CancellationToken ct)
    {
        var buf = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(buf.AsMemory(offset, length - offset), ct);
            if (read == 0) throw new EndOfStreamException("Unexpected EOF reading Redis payload.");
            offset += read;
        }
        return buf;
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(64);
        while (true)
        {
            var b = await ReadSingleByteAsync(stream, ct);
            if (b == '\r')
            {
                await ReadSingleByteAsync(stream, ct); // consume \n
                break;
            }
            bytes.Add(b);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
