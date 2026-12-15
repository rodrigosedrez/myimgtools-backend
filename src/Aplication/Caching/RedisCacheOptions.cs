namespace Aplication.Caching;

public sealed class RedisCacheOptions
{
    public const string SectionName = "Redis";

    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 6379;
    public string Password { get; set; } = string.Empty;
    public string KeyPrefix { get; set; } = "myimgtools:";
    public int DefaultTtlSeconds { get; set; } = 300;
    public bool Enabled { get; set; } = true;
}

public sealed record RedisStatusInfo(
    bool Enabled,
    bool Connected,
    string Endpoint,
    double? LatencyMs,
    long? KeyCount,
    string? Error = null);
