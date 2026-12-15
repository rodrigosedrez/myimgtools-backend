using Domain.Enums;

namespace MainApi.Messaging;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public bool Enabled { get; set; } = true;
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string Username { get; set; } = "myimgtools";
    public string Password { get; set; } = string.Empty;
    public string VirtualHost { get; set; } = "/";
    public string ExchangeName { get; set; } = "myimgtools.jobs.exchange";
    public string QueueName { get; set; } = "myimgtools.jobs.priority";
    public string RoutingKey { get; set; } = "jobs.process";
    public string DeadLetterExchange { get; set; } = "myimgtools.jobs.dlx";
    public string DeadLetterQueue { get; set; } = "myimgtools.jobs.dlq";
    public string DeadLetterRoutingKey { get; set; } = "jobs.dead";
    public byte MaxPriority { get; set; } = 10;
    public int MaxConcurrency { get; set; } = 3;
}

public sealed record QueuedJobMessage(
    Guid TicketId,
    Guid OwnerId,
    string Username,
    UserPlanTier PlanTier,
    byte Priority,
    string TargetService,
    string TargetPath,
    string SourceFileName,
    string SourceContentType,
    string StagedObjectKey,
    Dictionary<string, string> FormFields,
    string BearerToken,
    DateTime EnqueuedAtUtc);

public sealed record QueueTicketStatus(
    Guid TicketId,
    Guid OwnerId,
    string Username,
    UserPlanTier PlanTier,
    byte Priority,
    string TargetService,
    string TargetPath,
    string SourceFileName,
    string Status,
    long? ExecutionSequence,
    DateTime EnqueuedAtUtc,
    DateTime? StartedAtUtc,
    DateTime? CompletedAtUtc,
    long? ElapsedMs,
    string? ResultJson,
    string? ErrorMessage);

public sealed record RabbitMqStatusInfo(
    bool Enabled,
    bool Connected,
    string Host,
    string QueueName,
    string DeadLetterQueue,
    byte MaxPriority,
    int MaxConcurrency,
    uint? ReadyMessages,
    uint? DeadLetterMessages,
    uint? Consumers,
    string ManagementUrl,
    string? Error = null);
