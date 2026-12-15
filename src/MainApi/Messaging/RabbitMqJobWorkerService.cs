using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aplication.Storage;
using MainApi.Services;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MainApi.Messaging;

public sealed class RabbitMqJobWorkerService : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IRabbitMqJobQueueService _queueService;
    private readonly IObjectStorageService _storage;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GatewayOptions _gatewayOptions;
    private readonly ILogger<RabbitMqJobWorkerService> _logger;
    private long _executionCounter;

    public RabbitMqJobWorkerService(
        IRabbitMqJobQueueService queueService,
        IObjectStorageService storage,
        IHttpClientFactory httpClientFactory,
        IOptions<GatewayOptions> gatewayOptions,
        ILogger<RabbitMqJobWorkerService> logger)
    {
        _queueService = queueService;
        _storage = storage;
        _httpClientFactory = httpClientFactory;
        _gatewayOptions = gatewayOptions.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_queueService.Options.Enabled)
            return;

        var concurrency = Math.Clamp(_queueService.Options.MaxConcurrency, 1, 16);
        using var semaphore = new SemaphoreSlim(concurrency, concurrency);

        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IModel? channel = null;

            try
            {
                connection = _queueService.CreateDedicatedConnection("MyImgTools.MainApi.PriorityWorker");
                channel = connection.CreateModel();
                _queueService.EnsureTopology(channel);

                // Prefetch = MaxConcurrency garante distribuição justa respeitando a prioridade nativa do RabbitMQ
                channel.BasicQos(prefetchSize: 0, prefetchCount: (ushort)concurrency, global: false);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.Received += async (_, ea) =>
                {
                    await semaphore.WaitAsync(stoppingToken);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await ProcessDeliveryAsync(channel, ea, stoppingToken);
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }, stoppingToken);
                };

                channel.BasicConsume(
                    queue: _queueService.Options.QueueName,
                    autoAck: false,
                    consumer: consumer);

                _logger.LogInformation(
                    "RabbitMQ Priority Worker conectado em {Host} na fila '{Queue}' (MaxPriority={MaxP}, Concorrência={Conc}).",
                    _queueService.Options.Host, _queueService.Options.QueueName, _queueService.Options.MaxPriority, concurrency);

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RabbitMQ indisponível no momento; reconectando em 5 segundos...");
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                channel?.Dispose();
                connection?.Dispose();
            }
        }
    }

    private async Task ProcessDeliveryAsync(IModel channel, BasicDeliverEventArgs ea, CancellationToken ct)
    {
        QueuedJobMessage? msg = null;
        var sw = Stopwatch.StartNew();
        var seq = Interlocked.Increment(ref _executionCounter);

        try
        {
            var rawJson = Encoding.UTF8.GetString(ea.Body.ToArray());
            msg = JsonSerializer.Deserialize<QueuedJobMessage>(rawJson, JsonOptions)
                ?? throw new InvalidOperationException("Mensagem JSON inválida na fila RabbitMQ.");

            var startedAt = DateTime.UtcNow;
            await _queueService.UpdateTicketAsync(new QueueTicketStatus(
                msg.TicketId, msg.OwnerId, msg.Username, msg.PlanTier, msg.Priority,
                msg.TargetService, msg.TargetPath, msg.SourceFileName,
                Status: "Processing", ExecutionSequence: seq,
                msg.EnqueuedAtUtc, StartedAtUtc: startedAt, CompletedAtUtc: null,
                ElapsedMs: null, ResultJson: null, ErrorMessage: null), ct);

            var staged = await _storage.ReadAsync(msg.StagedObjectKey, ct)
                ?? throw new FileNotFoundException($"Arquivo temporário '{msg.StagedObjectKey}' não encontrado no storage.");

            var baseUrl = ResolveUpstreamBaseUrl(msg.TargetService);
            var targetUrl = $"{baseUrl.TrimEnd('/')}/api/v1/{msg.TargetPath.TrimStart('/')}";

            using var multipart = new MultipartFormDataContent();
            var fileFieldName = msg.TargetPath.Contains("thumbnail", StringComparison.OrdinalIgnoreCase) ? "baseMedia" : "file";
            var fileContent = new ByteArrayContent(staged.Bytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(
                string.IsNullOrWhiteSpace(msg.SourceContentType) ? "application/octet-stream" : msg.SourceContentType);
            multipart.Add(fileContent, fileFieldName, msg.SourceFileName);

            foreach (var kv in msg.FormFields)
                multipart.Add(new StringContent(kv.Value), kv.Key);

            var client = _httpClientFactory.CreateClient("GatewayClient");
            using var req = new HttpRequestMessage(HttpMethod.Post, targetUrl) { Content = multipart };
            if (!string.IsNullOrWhiteSpace(msg.BearerToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", msg.BearerToken);

            using var res = await client.SendAsync(req, ct);
            var resBody = await res.Content.ReadAsStringAsync(ct);

            sw.Stop();
            if (!res.IsSuccessStatusCode)
            {
                await _queueService.UpdateTicketAsync(new QueueTicketStatus(
                    msg.TicketId, msg.OwnerId, msg.Username, msg.PlanTier, msg.Priority,
                    msg.TargetService, msg.TargetPath, msg.SourceFileName,
                    Status: "Failed", ExecutionSequence: seq,
                    msg.EnqueuedAtUtc, StartedAtUtc: startedAt, CompletedAtUtc: DateTime.UtcNow,
                    ElapsedMs: sw.ElapsedMilliseconds, ResultJson: null,
                    ErrorMessage: $"HTTP {(int)res.StatusCode}: {resBody}"), ct);

                // NACK sem requeue -> RabbitMQ envia automaticamente para a Dead-Letter Queue (DLQ)
                SafeNack(channel, ea.DeliveryTag);
                return;
            }

            await _queueService.UpdateTicketAsync(new QueueTicketStatus(
                msg.TicketId, msg.OwnerId, msg.Username, msg.PlanTier, msg.Priority,
                msg.TargetService, msg.TargetPath, msg.SourceFileName,
                Status: "Completed", ExecutionSequence: seq,
                msg.EnqueuedAtUtc, StartedAtUtc: startedAt, CompletedAtUtc: DateTime.UtcNow,
                ElapsedMs: sw.ElapsedMilliseconds, ResultJson: resBody, ErrorMessage: null), ct);

            SafeAck(channel, ea.DeliveryTag);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(ex, "Erro ao processar mensagem {DeliveryTag} na fila RabbitMQ; enviando para DLQ.", ea.DeliveryTag);

            if (msg is not null)
            {
                await _queueService.UpdateTicketAsync(new QueueTicketStatus(
                    msg.TicketId, msg.OwnerId, msg.Username, msg.PlanTier, msg.Priority,
                    msg.TargetService, msg.TargetPath, msg.SourceFileName,
                    Status: "Failed", ExecutionSequence: seq,
                    msg.EnqueuedAtUtc, StartedAtUtc: null, CompletedAtUtc: DateTime.UtcNow,
                    ElapsedMs: sw.ElapsedMilliseconds, ResultJson: null, ErrorMessage: ex.Message), ct);
            }

            SafeNack(channel, ea.DeliveryTag);
        }
    }

    private string ResolveUpstreamBaseUrl(string service) => service.Trim().ToLowerInvariant() switch
    {
        "media" => _gatewayOptions.MediaProcessorBaseUrl,
        "ai" => _gatewayOptions.AiImageStudioBaseUrl,
        "converter" => _gatewayOptions.ImageConverterBaseUrl,
        _ => throw new InvalidOperationException($"Serviço de fila '{service}' não suportado.")
    };

    private static void SafeAck(IModel channel, ulong deliveryTag)
    {
        lock (channel)
        {
            if (channel.IsOpen) channel.BasicAck(deliveryTag, multiple: false);
        }
    }

    private static void SafeNack(IModel channel, ulong deliveryTag)
    {
        lock (channel)
        {
            if (channel.IsOpen) channel.BasicNack(deliveryTag, multiple: false, requeue: false);
        }
    }
}
