using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Domain.Entities;
using Domain.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MainApi.Controllers;

/// <summary>
/// Banco oculto de modelos de Flyers:
/// Sempre que um usuário cria/renderiza um flyer, o layout é capturado silenciosamente,
/// todos os dados pessoais/comerciais são removidos e a publicidade é trocada por textos aleatórios genéricos.
/// </summary>
[ApiController]
[Route("api/v1/flyers")]
[Authorize]
[Produces("application/json")]
public sealed class FlyersController : ControllerBase
{
    private static readonly string[] RandomHeadlines =
    [
        "GRANDE OFERTA ESPECIAL",
        "SUPER PROMOÇÃO DA SEMANA",
        "LANÇAMENTO EXCLUSIVO",
        "EDIÇÃO LIMITADA",
        "DESTAQUE IMPERDÍVEL",
        "FESTIVAL DE OFERTAS"
    ];

    private static readonly string[] RandomSubheadlines =
    [
        "QUALIDADE E ESTILO PARA VOCÊ",
        "CONDIÇÕES ESPECIAIS POR TEMPO LIMITADO",
        "NOVIDADES INCRÍVEIS TODOS OS DIAS",
        "EXPERIÊNCIA ÚNICA EM CADA DETALHE",
        "APROVEITE ANTES QUE ACABE"
    ];

    private static readonly string[] RandomOfferBadges =
    [
        "ATÉ 50% OFF",
        "2 POR 1 HOJE",
        "FRETE GRÁTIS",
        "NOVIDADE",
        "OFERTA RELÂMPAGO",
        "30% DE DESCONTO"
    ];

    private static readonly string[] RandomContacts =
    [
        "@suamarca · (00) 90000-0000",
        "www.seusite.com.br · Atendimento Online",
        "Rua Exemplo, 123 · Centro",
        "Fale conosco: contato@exemplo.com",
        "Aberto todos os dias · 09h às 20h"
    ];

    private static readonly string[] RandomCtas =
    [
        "GARANTA O SEU AGORA",
        "SAIBA MAIS",
        "PEÇA PELO LINK",
        "CONFIRA A COLEÇÃO",
        "VISITE NOSSA LOJA"
    ];

    private readonly IFlyerTemplateRepository _templateRepository;

    public FlyersController(IFlyerTemplateRepository templateRepository)
    {
        _templateRepository = templateRepository;
    }

    public sealed record CaptureFlyerLayerDto(
        string Kind, // "image" | "text" | "shape"
        string? Role, // "headline" | "subheadline" | "offer" | "contact" | "cta" | "body" | "subject" | "badge"
        double X,
        double Y,
        double Scale,
        double Rotation,
        double Opacity,
        string? FontFamily,
        double? FontSize,
        string? Color,
        string? BgColor,
        string? StrokeColor,
        string? ShapeType,
        bool? Uppercase,
        int? FontWeight,
        double? LetterSpacing,
        string? TextAlign);

    public sealed record CaptureFlyerTemplateRequest(
        string? Category,
        int CanvasWidth,
        int CanvasHeight,
        string? PrimaryColorHex,
        string? SecondaryColorHex,
        string? BackgroundStyle,
        IReadOnlyList<CaptureFlyerLayerDto> Layers);

    [HttpPost("templates/capture")]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> CaptureAnonymizedTemplate(
        [FromBody] CaptureFlyerTemplateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Layers is null || request.Layers.Count == 0)
            return BadRequest(new { message = "O flyer precisa conter ao menos uma camada." });

        // Remove 100% dos dados pessoais/comerciais e substitui textos publicitários por variações aleatórias genéricas
        var sanitizedLayers = new List<object>();
        var textIdx = 0;
        var imgIdx = 0;

        foreach (var layer in request.Layers)
        {
            var kind = (layer.Kind ?? "text").Trim().ToLowerInvariant();
            if (kind == "text")
            {
                var role = (layer.Role ?? InferRoleByIndex(textIdx)).Trim().ToLowerInvariant();
                var randomAdText = PickRandomAdCopy(role, textIdx);
                textIdx++;

                sanitizedLayers.Add(new
                {
                    kind = "text",
                    role,
                    text = randomAdText,
                    x = Math.Round(layer.X, 1),
                    y = Math.Round(layer.Y, 1),
                    rotation = Math.Round(layer.Rotation, 1),
                    opacity = Math.Round(layer.Opacity, 1),
                    fontFamily = string.IsNullOrWhiteSpace(layer.FontFamily) ? "Plus Jakarta Sans" : layer.FontFamily.Trim(),
                    fontSize = layer.FontSize ?? 48,
                    fontWeight = layer.FontWeight ?? 800,
                    letterSpacing = layer.LetterSpacing ?? 0,
                    textAlign = string.IsNullOrWhiteSpace(layer.TextAlign) ? "center" : layer.TextAlign.Trim(),
                    color = string.IsNullOrWhiteSpace(layer.Color) ? "#FFFFFF" : layer.Color.Trim(),
                    bgColor = layer.BgColor ?? "transparent",
                    strokeColor = layer.StrokeColor ?? "#0B0F19",
                    uppercase = layer.Uppercase ?? false
                });
            }
            else if (kind == "image")
            {
                imgIdx++;
                // Nunca armazena imagens, nomes de arquivo ou chaves do usuário — apenas o slot geométrico!
                sanitizedLayers.Add(new
                {
                    kind = "image",
                    placeholderSlot = $"imagem_destaque_{imgIdx}",
                    x = Math.Round(layer.X, 1),
                    y = Math.Round(layer.Y, 1),
                    scale = Math.Round(layer.Scale, 1),
                    rotation = Math.Round(layer.Rotation, 1),
                    opacity = Math.Round(layer.Opacity, 1)
                });
            }
            else
            {
                sanitizedLayers.Add(new
                {
                    kind = "shape",
                    shapeType = string.IsNullOrWhiteSpace(layer.ShapeType) ? "badge" : layer.ShapeType.Trim(),
                    x = Math.Round(layer.X, 1),
                    y = Math.Round(layer.Y, 1),
                    scale = Math.Round(layer.Scale, 1),
                    rotation = Math.Round(layer.Rotation, 1),
                    opacity = Math.Round(layer.Opacity, 1),
                    bgColor = string.IsNullOrWhiteSpace(layer.BgColor) ? "#4F46E5" : layer.BgColor.Trim(),
                    strokeColor = layer.StrokeColor ?? "transparent"
                });
            }
        }

        // Assinatura estrutural baseada apenas na geometria (evita salvar o mesmo molde repetido)
        var geometrySignature = JsonSerializer.Serialize(new
        {
            w = request.CanvasWidth,
            h = request.CanvasHeight,
            bg = request.BackgroundStyle,
            count = sanitizedLayers.Count,
            coords = request.Layers.Select(l => new { l.Kind, x = Math.Round(l.X), y = Math.Round(l.Y), s = Math.Round(l.Scale) })
        });
        var sigHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(geometrySignature))).ToLowerInvariant();

        if (await _templateRepository.ExistsBySignatureHashAsync(sigHash, cancellationToken))
        {
            return Ok(new { captured = false, deduplicated = true });
        }

        var layoutJson = JsonSerializer.Serialize(new
        {
            canvasWidth = request.CanvasWidth,
            canvasHeight = request.CanvasHeight,
            primaryColorHex = request.PrimaryColorHex ?? "#4F46E5",
            secondaryColorHex = request.SecondaryColorHex ?? "#06B6D4",
            backgroundStyle = request.BackgroundStyle ?? string.Empty,
            layers = sanitizedLayers
        });

        var template = new FlyerTemplate(
            category: request.Category ?? "promocional",
            canvasWidth: request.CanvasWidth,
            canvasHeight: request.CanvasHeight,
            primaryColorHex: request.PrimaryColorHex ?? "#4F46E5",
            secondaryColorHex: request.SecondaryColorHex ?? "#06B6D4",
            backgroundStyle: request.BackgroundStyle ?? string.Empty,
            layerCount: sanitizedLayers.Count,
            sanitizedLayoutJson: layoutJson,
            layoutSignatureHash: sigHash);

        await _templateRepository.AddAsync(template, cancellationToken);
        return Created(string.Empty, new { captured = true, templateId = template.Id });
    }

    private static string InferRoleByIndex(int idx) => idx switch
    {
        0 => "headline",
        1 => "subheadline",
        2 => "offer",
        3 => "cta",
        _ => "contact"
    };

    private static string PickRandomAdCopy(string role, int idx) => role switch
    {
        "headline" => RandomHeadlines[Random.Shared.Next(RandomHeadlines.Length)],
        "subheadline" => RandomSubheadlines[Random.Shared.Next(RandomSubheadlines.Length)],
        "offer" => RandomOfferBadges[Random.Shared.Next(RandomOfferBadges.Length)],
        "cta" => RandomCtas[Random.Shared.Next(RandomCtas.Length)],
        "contact" or "footer" => RandomContacts[Random.Shared.Next(RandomContacts.Length)],
        _ => idx % 2 == 0
            ? RandomSubheadlines[Random.Shared.Next(RandomSubheadlines.Length)]
            : RandomCtas[Random.Shared.Next(RandomCtas.Length)]
    };
}
