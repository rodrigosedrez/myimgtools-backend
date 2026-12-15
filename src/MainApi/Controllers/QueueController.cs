using System.Security.Claims;
using Aplication.Storage;
using Domain.Enums;
using Domain.Repositories;
using MainApi.Messaging;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MainApi.Controllers;

[ApiController]
[Route("api/v1/queue")]
[Produces("application/json")]
public class QueueController : ControllerBase
{
    private static readonly HashSet<string> AllowedServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "media", "ai", "converter"
    };

    private readonly IRabbitMqJobQueueService _queueService;
    private readonly IObjectStorageService _storage;
    private readonly IUserAccountRepository _userRepository;

    public QueueController(
        IRabbitMqJobQueueService queueService,
        IObjectStorageService storage,
        IUserAccountRepository userRepository)
    {
        _queueService = queueService;
        _storage = storage;
        _userRepository = userRepository;
    }

    // Status da fila prioritária RabbitMQ + Dead-Letter Queue (requer autenticação)
    [HttpGet("stats")]
    [Authorize]
    public async Task<ActionResult<RabbitMqStatusInfo>> Stats(CancellationToken ct)
    {
        var status = await _queueService.GetStatusAsync(ct);
        return Ok(status);
    }

    // Enfileira qualquer tarefa de processamento (media / ai / converter) respeitando a prioridade do plano (Pro=9 > Standard=5 > Free=1)
    [HttpPost("enqueue/{service}/{**targetPath}")]
    [Authorize(Policy = "media.write")]
    [DisableRequestSizeLimit]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Enqueue(
        string service,
        string targetPath,
        CancellationToken ct)
    {
        if (!AllowedServices.Contains(service))
            return BadRequest(new { message = $"Serviço '{service}' inválido. Use: media, ai ou converter." });

        if (!Request.HasFormContentType)
            return BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

        var form = await Request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? form.Files.GetFile("baseMedia") ?? form.Files.FirstOrDefault();
        if (file is null || file.Length == 0)
            return BadRequest(new { message = "Envie ao menos um arquivo no campo 'file'." });

        var ownerIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        var ownerId = Guid.TryParse(ownerIdStr, out var parsedOwner) ? parsedOwner : Guid.Empty;
        var username = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue("client_id") ?? "anonymous";

        // Consulta o plano real do usuário no PostgreSQL (nunca confia no cliente para prioridade!)
        var planTier = UserPlanTier.Free;
        if (User.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } uname)
        {
            var dbUser = await _userRepository.GetByUsernameAsync(uname, ct);
            if (dbUser is not null) planTier = dbUser.PlanTier;
        }
        else if (Enum.TryParse<UserPlanTier>(User.FindFirstValue("plan"), true, out var claimPlan))
        {
            planTier = claimPlan;
        }

        var priority = planTier.ToRabbitMqPriority();

        // Salva o arquivo em staging durável (Cloudflare R2 ou volume local) para manter a mensagem AMQP leve e persistente
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var staged = await _storage.SaveAsync(
            "queue-staging",
            file.FileName,
            ms.ToArray(),
            string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
            ct);

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in form)
        {
            var val = kv.Value.FirstOrDefault();
            if (val is not null) fields[kv.Key] = val;
        }

        var authHeader = Request.Headers.Authorization.ToString();
        var bearer = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authHeader["Bearer ".Length..].Trim()
            : string.Empty;

        var message = new QueuedJobMessage(
            TicketId: Guid.NewGuid(),
            OwnerId: ownerId,
            Username: username,
            PlanTier: planTier,
            Priority: priority,
            TargetService: service.ToLowerInvariant(),
            TargetPath: targetPath.TrimStart('/'),
            SourceFileName: file.FileName,
            SourceContentType: string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
            StagedObjectKey: staged.StorageKey,
            FormFields: fields,
            BearerToken: bearer,
            EnqueuedAtUtc: DateTime.UtcNow);

        var ticket = await _queueService.EnqueueAsync(message, ct);

        return Accepted($"/api/v1/queue/jobs/{ticket.TicketId}", new
        {
            ticketId = ticket.TicketId,
            status = ticket.Status,
            planTier = ticket.PlanTier,
            priority = ticket.Priority,
            queueName = _queueService.Options.QueueName,
            statusUrl = $"/api/v1/queue/jobs/{ticket.TicketId}",
            message = $"Tarefa enfileirada com sucesso no RabbitMQ (Plano {ticket.PlanTier} · Prioridade {ticket.Priority}/10)."
        });
    }

    // Consulta status e resultado de um ticket enfileirado
    [HttpGet("jobs/{ticketId:guid}")]
    [Authorize]
    public async Task<ActionResult<QueueTicketStatus>> GetJob(Guid ticketId, CancellationToken ct)
    {
        var ticket = await _queueService.GetTicketAsync(ticketId, ct);
        if (ticket is null)
            return NotFound(new { message = "Ticket não encontrado." });

        return Ok(ticket);
    }

    // Lista tickets recentes (Admin vê todos os usuários; usuário comum vê os próprios)
    [HttpGet("jobs")]
    [Authorize]
    public ActionResult<IReadOnlyList<QueueTicketStatus>> ListJobs([FromQuery] int limit = 50)
    {
        var isAdmin = string.Equals(User.FindFirstValue(ClaimTypes.Role), "Admin", StringComparison.OrdinalIgnoreCase);
        Guid? ownerFilter = null;
        if (!isAdmin)
        {
            var sub = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
            if (Guid.TryParse(sub, out var oid)) ownerFilter = oid;
        }

        return Ok(_queueService.GetRecentTickets(ownerFilter, limit));
    }
}
