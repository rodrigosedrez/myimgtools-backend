using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aplication.Caching;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace MainApi.Messaging;

public interface IRabbitMqJobQueueService
{
    RabbitMqOptions Options { get; }
    Task<QueueTicketStatus> EnqueueAsync(QueuedJobMessage message, CancellationToken ct = default);
    Task<QueueTicketStatus?> GetTicketAsync(Guid ticketId, CancellationToken ct = default);
    IReadOnlyList<QueueTicketStatus> GetRecentTickets(Guid? ownerIdFilter = null, int maxItems = 50);
    Task UpdateTicketAsync(QueueTicketStatus status, CancellationToken ct = default);
    Task<RabbitMqStatusInfo> GetStatusAsync(CancellationToken ct = default);
    IConnection CreateDedicatedConnection(string clientName);
    void EnsureTopology(IModel channel);
}

public sealed class RabbitMqJobQueueService : IRabbitMqJobQueueService, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly RabbitMqOptions _options;
    private readonly IRedisCacheService _cache;
    private readonly object _connLock = new();
    private readonly ConcurrentDictionary<Guid, QueueTicketStatus> _tickets = new();
    private IConnection? _publishConnection;

    public RabbitMqOptions Options => _options;

    public RabbitMqJobQueueService(IOptions<RabbitMqOptions> options, IRedisCacheService cache)
    {
        _options = options.Value;
        _cache = cache;
    }

    public IConnection CreateDedicatedConnection(string clientName)
    {
        var factory = new ConnectionFactory
        {
            HostName = _options.Host,
            Port = _options.Port,
            UserName = _options.Username,
            Password = _options.Password,
            VirtualHost = _options.VirtualHost,
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            RequestedHeartbeat = TimeSpan.FromSeconds(30)
        };
        return factory.CreateConnection(clientName);
    }

    private IConnection GetPublishConnection()
    {
        lock (_connLock)
        {
            if (_publishConnection is { IsOpen: true })
                return _publishConnection;

            _publishConnection?.Dispose();
            _publishConnection = CreateDedicatedConnection("MyImgTools.MainApi.Publisher");
            return _publishConnection;
        }
    }

    public void EnsureTopology(IModel channel)
    {
        // 1. Dead-Letter Exchange + Dead-Letter Queue (garantia contra perda de mensagens com erro)
        channel.ExchangeDeclare(_options.DeadLetterExchange, ExchangeType.Direct, durable: true, autoDelete: false);
        channel.QueueDeclare(_options.DeadLetterQueue, durable: true, exclusive: false, autoDelete: false);
        channel.QueueBind(_options.DeadLetterQueue, _options.DeadLetterExchange, _options.DeadLetterRoutingKey);

        // 2. Exchange Principal + Fila Persistente com Prioridade Nativa (x-max-priority: 10)
        channel.ExchangeDeclare(_options.ExchangeName, ExchangeType.Direct, durable: true, autoDelete: false);

        var queueArgs = new Dictionary<string, object>
        {
            ["x-max-priority"] = (int)_options.MaxPriority,
            ["x-dead-letter-exchange"] = _options.DeadLetterExchange,
            ["x-dead-letter-routing-key"] = _options.DeadLetterRoutingKey
        };

        channel.QueueDeclare(
            queue: _options.QueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: queueArgs);

        channel.QueueBind(_options.QueueName, _options.ExchangeName, _options.RoutingKey);
    }

    public async Task<QueueTicketStatus> EnqueueAsync(QueuedJobMessage message, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            throw new InvalidOperationException("RabbitMQ está desabilitado na configuração.");

        var ticket = new QueueTicketStatus(
            TicketId: message.TicketId,
            OwnerId: message.OwnerId,
            Username: message.Username,
            PlanTier: message.PlanTier,
            Priority: message.Priority,
            TargetService: message.TargetService,
            TargetPath: message.TargetPath,
            SourceFileName: message.SourceFileName,
            Status: "Queued",
            ExecutionSequence: null,
            EnqueuedAtUtc: message.EnqueuedAtUtc,
            StartedAtUtc: null,
            CompletedAtUtc: null,
            ElapsedMs: null,
            ResultJson: null,
            ErrorMessage: null);

        await UpdateTicketAsync(ticket, ct);

        var conn = GetPublishConnection();
        using var channel = conn.CreateModel();
        EnsureTopology(channel);

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, JsonOptions));
        var props = channel.CreateBasicProperties();
        props.Persistent = true; // DeliveryMode = 2 (salvo em disco no RabbitMQ!)
        props.DeliveryMode = 2;
        props.Priority = Math.Min(message.Priority, _options.MaxPriority);
        props.ContentType = "application/json";
        props.MessageId = message.TicketId.ToString();
        props.Headers = new Dictionary<string, object>
        {
            ["x-plan-tier"] = message.PlanTier.ToString(),
            ["x-owner-id"] = message.OwnerId.ToString(),
            ["x-target-service"] = message.TargetService
        };

        channel.BasicPublish(
            exchange: _options.ExchangeName,
            routingKey: _options.RoutingKey,
            mandatory: false,
            basicProperties: props,
            body: body);

        return ticket;
    }

    public async Task UpdateTicketAsync(QueueTicketStatus status, CancellationToken ct = default)
    {
        _tickets[status.TicketId] = status;
        await _cache.SetAsync($"queue:ticket:{status.TicketId}", status, TimeSpan.FromHours(6), ct);
    }

    public async Task<QueueTicketStatus?> GetTicketAsync(Guid ticketId, CancellationToken ct = default)
    {
        if (_tickets.TryGetValue(ticketId, out var mem))
            return mem;

        return await _cache.GetAsync<QueueTicketStatus>($"queue:ticket:{ticketId}", ct);
    }

    public IReadOnlyList<QueueTicketStatus> GetRecentTickets(Guid? ownerIdFilter = null, int maxItems = 50)
    {
        IEnumerable<QueueTicketStatus> query = _tickets.Values;
        if (ownerIdFilter.HasValue)
            query = query.Where(t => t.OwnerId == ownerIdFilter.Value);

        return query
            .OrderByDescending(t => t.EnqueuedAtUtc)
            .Take(Math.Clamp(maxItems, 1, 200))
            .ToList();
    }

    public Task<RabbitMqStatusInfo> GetStatusAsync(CancellationToken ct = default)
    {
        var mgmtUrl = "http://localhost:15672";
        if (!_options.Enabled)
        {
            return Task.FromResult(new RabbitMqStatusInfo(
                false, false, _options.Host, _options.QueueName, _options.DeadLetterQueue,
                _options.MaxPriority, _options.MaxConcurrency, null, null, null, mgmtUrl, "Desabilitado."));
        }

        try
        {
            var conn = GetPublishConnection();
            using var channel = conn.CreateModel();
            EnsureTopology(channel);

            var mainQueue = channel.QueueDeclarePassive(_options.QueueName);
            var dlq = channel.QueueDeclarePassive(_options.DeadLetterQueue);

            return Task.FromResult(new RabbitMqStatusInfo(
                Enabled: true,
                Connected: true,
                Host: $"{_options.Host}:{_options.Port}",
                QueueName: _options.QueueName,
                DeadLetterQueue: _options.DeadLetterQueue,
                MaxPriority: _options.MaxPriority,
                MaxConcurrency: _options.MaxConcurrency,
                ReadyMessages: mainQueue.MessageCount,
                DeadLetterMessages: dlq.MessageCount,
                Consumers: mainQueue.ConsumerCount,
                ManagementUrl: mgmtUrl));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new RabbitMqStatusInfo(
                true, false, $"{_options.Host}:{_options.Port}", _options.QueueName, _options.DeadLetterQueue,
                _options.MaxPriority, _options.MaxConcurrency, null, null, null, mgmtUrl, ex.Message));
        }
    }

    public void Dispose()
    {
        _publishConnection?.Dispose();
    }
}
