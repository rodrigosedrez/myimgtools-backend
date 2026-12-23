using System.Collections.Concurrent;
using System.Globalization;
using Domain.Enums;

namespace Aplication.Billing;

public sealed record BillingOfferDto(
    string Code,
    BillingOfferType OfferType,
    BillingRegion Region,
    string Locale,
    string Name,
    string Description,
    string Currency,
    long UnitAmountCents,
    decimal DisplayAmount,
    string FormattedPrice,
    string? BillingInterval,
    int CreditsGranted,
    UserPlanTier? GrantsPlanTier,
    byte? QueuePriority,
    string[] SupportedPaymentMethods);

public sealed record ServiceCreditCostDto(
    string OperationCode,
    string Microservice,
    string Endpoint,
    string NamePtBr,
    string NameEnUs,
    string NameEs419,
    int CreditsCost,
    string ExecutionMode,
    string Notes);

public sealed record RegionalBillingCatalogDto(
    BillingRegion Region,
    string Locale,
    string Currency,
    string Provider,
    bool StripeConfigured,
    IReadOnlyList<BillingOfferDto> Offers,
    IReadOnlyList<ServiceCreditCostDto> ServiceCosts);

public static class BillingCatalog
{
    public const string OfferPaidMonthly = "paid_monthly";
    public const string OfferCreditsSmall = "credits_pack_small";
    public const string OfferCreditsMedium = "credits_pack_medium";
    public const string OfferCreditsLarge = "credits_pack_large";

    public sealed record OfferPriceOverride(decimal DisplayAmount, int CreditsGranted);

    private static readonly ConcurrentDictionary<string, int> _serviceCostOverrides = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, OfferPriceOverride> _offerOverrides = new(StringComparer.OrdinalIgnoreCase);

    public static void ApplyDynamicOverrides(
        IReadOnlyDictionary<string, int>? serviceCosts,
        IReadOnlyDictionary<string, OfferPriceOverride>? offerOverrides)
    {
        _serviceCostOverrides.Clear();
        if (serviceCosts is not null)
        {
            foreach (var kv in serviceCosts)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value >= 0)
                    _serviceCostOverrides[kv.Key.Trim()] = kv.Value;
            }
        }

        _offerOverrides.Clear();
        if (offerOverrides is not null)
        {
            foreach (var kv in offerOverrides)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value.DisplayAmount > 0 && kv.Value.CreditsGranted > 0)
                    _offerOverrides[kv.Key.Trim()] = kv.Value;
            }
        }
    }

    private static string FormatOfferPrice(BillingRegion region, decimal amount, string? interval)
    {
        var suffix = interval == "month"
            ? region switch { BillingRegion.BR => "/mês", BillingRegion.LATAM => "/mes", _ => "/mo" }
            : string.Empty;

        return region switch
        {
            BillingRegion.BR => $"R$ {amount.ToString("N2", new CultureInfo("pt-BR"))}{suffix}",
            BillingRegion.LATAM => $"US$ {amount.ToString("N2", CultureInfo.InvariantCulture)}{suffix}",
            _ => $"${amount.ToString("N2", CultureInfo.InvariantCulture)}{suffix}"
        };
    }

    public static IReadOnlyList<BillingOfferDto> GetOffers(BillingRegion region)
    {
        var baseOffers = GetBaseOffers(region);
        if (_offerOverrides.IsEmpty) return baseOffers;

        var list = new List<BillingOfferDto>(baseOffers.Count);
        foreach (var offer in baseOffers)
        {
            var key = $"{region}:{offer.Code}";
            if (_offerOverrides.TryGetValue(key, out var ov))
            {
                var cents = (long)Math.Round(ov.DisplayAmount * 100m, MidpointRounding.AwayFromZero);
                list.Add(offer with
                {
                    DisplayAmount = ov.DisplayAmount,
                    UnitAmountCents = cents,
                    FormattedPrice = FormatOfferPrice(region, ov.DisplayAmount, offer.BillingInterval),
                    CreditsGranted = ov.CreditsGranted
                });
            }
            else
            {
                list.Add(offer);
            }
        }
        return list;
    }

    private static IReadOnlyList<BillingOfferDto> GetBaseOffers(BillingRegion region) => region switch
    {
        BillingRegion.BR =>
        [
            new(
                Code: OfferPaidMonthly,
                OfferType: BillingOfferType.Subscription,
                Region: BillingRegion.BR,
                Locale: "pt-BR",
                Name: "Plano Paid (Mensal)",
                Description: "500 créditos/mês + fila prioritária + biblioteca persistente (até 250 itens) + todos os recursos de imagem, áudio e vídeo com IA.",
                Currency: "BRL",
                UnitAmountCents: 3990,
                DisplayAmount: 39.90m,
                FormattedPrice: "R$ 39,90/mês",
                BillingInterval: "month",
                CreditsGranted: 500,
                GrantsPlanTier: UserPlanTier.Paid,
                QueuePriority: UserPlanTier.Paid.ToRabbitMqPriority(),
                SupportedPaymentMethods: ["card"]),
            new(
                Code: OfferCreditsSmall,
                OfferType: BillingOfferType.CreditPack,
                Region: BillingRegion.BR,
                Locale: "pt-BR",
                Name: "Pacote Recarga P (+200 créditos)",
                Description: "200 créditos avulsos que não expiram. Pagamento via Pix ou Cartão.",
                Currency: "BRL",
                UnitAmountCents: 1990,
                DisplayAmount: 19.90m,
                FormattedPrice: "R$ 19,90",
                BillingInterval: null,
                CreditsGranted: 200,
                GrantsPlanTier: null,
                QueuePriority: null,
                SupportedPaymentMethods: ["card", "pix"]),
            new(
                Code: OfferCreditsMedium,
                OfferType: BillingOfferType.CreditPack,
                Region: BillingRegion.BR,
                Locale: "pt-BR",
                Name: "Pacote Recarga M (+700 créditos)",
                Description: "700 créditos avulsos com melhor custo por imagem. Pagamento via Pix ou Cartão.",
                Currency: "BRL",
                UnitAmountCents: 4990,
                DisplayAmount: 49.90m,
                FormattedPrice: "R$ 49,90",
                BillingInterval: null,
                CreditsGranted: 700,
                GrantsPlanTier: null,
                QueuePriority: null,
                SupportedPaymentMethods: ["card", "pix"]),
            new(
                Code: OfferCreditsLarge,
                OfferType: BillingOfferType.CreditPack,
                Region: BillingRegion.BR,
                Locale: "pt-BR",
                Name: "Pacote Recarga G Agência (+2.000 créditos)",
                Description: "2.000 créditos avulsos para alto volume de catálogos e e-commerce. Pagamento via Pix ou Cartão.",
                Currency: "BRL",
                UnitAmountCents: 15990,
                DisplayAmount: 159.90m,
                FormattedPrice: "R$ 159,90",
                BillingInterval: null,
                CreditsGranted: 2000,
                GrantsPlanTier: null,
                QueuePriority: null,
                SupportedPaymentMethods: ["card", "pix"])
        ],
        BillingRegion.LATAM =>
        [
            new(
                Code: OfferPaidMonthly,
                OfferType: BillingOfferType.Subscription,
                Region: BillingRegion.LATAM,
                Locale: "es-419",
                Name: "Plan Paid (Mensual)",
                Description: "500 créditos/mes + cola prioritaria + biblioteca persistente (hasta 250 elementos) + todas las herramientas de imagen, audio y video con IA.",
                Currency: "USD",
                UnitAmountCents: 900,
                DisplayAmount: 9.00m,
                FormattedPrice: "US$ 9.00/mes",
                BillingInterval: "month",
                CreditsGranted: 500,
                GrantsPlanTier: UserPlanTier.Paid,
                QueuePriority: UserPlanTier.Paid.ToRabbitMqPriority(),
                SupportedPaymentMethods: ["card"]),
            new(
                Code: OfferCreditsSmall,
                OfferType: BillingOfferType.CreditPack,
                Region: BillingRegion.LATAM,
                Locale: "es-419",
                Name: "Paquete Recarga P (+200 créditos)",
                Description: "200 créditos sin vencimiento para edición e IA.",
                Currency: "USD",
                UnitAmountCents: 500,
                DisplayAmount: 5.00m,
                FormattedPrice: "US$ 5.00",
                BillingInterval: null,
                CreditsGranted: 200,
                GrantsPlanTier: null,
                QueuePriority: null,
                SupportedPaymentMethods: ["card"]),
            new(
                Code: OfferCreditsMedium,
                OfferType: BillingOfferType.CreditPack,
                Region: BillingRegion.LATAM,
                Locale: "es-419",
                Name: "Paquete Recarga M (+700 créditos)",
                Description: "700 créditos sin vencimiento con mejor costo por imagen.",
                Currency: "USD",
                UnitAmountCents: 1200,
                DisplayAmount: 12.00m,
                FormattedPrice: "US$ 12.00",
                BillingInterval: null,
                CreditsGranted: 700,
                GrantsPlanTier: null,
                QueuePriority: null,
                SupportedPaymentMethods: ["card"]),
            new(
                Code: OfferCreditsLarge,
                OfferType: BillingOfferType.CreditPack,
                Region: BillingRegion.LATAM,
                Locale: "es-419",
                Name: "Paquete Recarga G Agencia (+2.000 créditos)",
                Description: "2.000 créditos sin vencimiento para catálogos de alto volumen.",
                Currency: "USD",
                UnitAmountCents: 3990,
                DisplayAmount: 39.90m,
                FormattedPrice: "US$ 39.90",
                BillingInterval: null,
                CreditsGranted: 2000,
                GrantsPlanTier: null,
                QueuePriority: null,
                SupportedPaymentMethods: ["card"])
        ],
        _ =>
        [
            new(
                Code: OfferPaidMonthly,
                OfferType: BillingOfferType.Subscription,
                Region: BillingRegion.US,
                Locale: "en-US",
                Name: "Paid Plan (Monthly)",
                Description: "500 monthly credits + priority queue + persistent library (up to 250 items) + full image, audio & video AI suite.",
                Currency: "USD",
                UnitAmountCents: 1900,
                DisplayAmount: 19.00m,
                FormattedPrice: "$19.00/mo",
                BillingInterval: "month",
                CreditsGranted: 500,
                GrantsPlanTier: UserPlanTier.Paid,
                QueuePriority: UserPlanTier.Paid.ToRabbitMqPriority(),
                SupportedPaymentMethods: ["card"]),
            new(
                Code: OfferCreditsSmall,
                OfferType: BillingOfferType.CreditPack,
                Region: BillingRegion.US,
                Locale: "en-US",
                Name: "Credit Pack S (+200 credits)",
                Description: "200 never-expiring pay-as-you-go credits.",
                Currency: "USD",
                UnitAmountCents: 900,
                DisplayAmount: 9.00m,
                FormattedPrice: "$9.00",
                BillingInterval: null,
                CreditsGranted: 200,
                GrantsPlanTier: null,
                QueuePriority: null,
                SupportedPaymentMethods: ["card"]),
            new(
                Code: OfferCreditsMedium,
                OfferType: BillingOfferType.CreditPack,
                Region: BillingRegion.US,
                Locale: "en-US",
                Name: "Credit Pack M (+700 credits)",
                Description: "700 never-expiring credits with lower unit cost.",
                Currency: "USD",
                UnitAmountCents: 2500,
                DisplayAmount: 25.00m,
                FormattedPrice: "$25.00",
                BillingInterval: null,
                CreditsGranted: 700,
                GrantsPlanTier: null,
                QueuePriority: null,
                SupportedPaymentMethods: ["card"]),
            new(
                Code: OfferCreditsLarge,
                OfferType: BillingOfferType.CreditPack,
                Region: BillingRegion.US,
                Locale: "en-US",
                Name: "Credit Pack L Agency (+2,000 credits)",
                Description: "2,000 never-expiring credits built for high-volume sellers and agencies.",
                Currency: "USD",
                UnitAmountCents: 6990,
                DisplayAmount: 69.90m,
                FormattedPrice: "$69.90",
                BillingInterval: null,
                CreditsGranted: 2000,
                GrantsPlanTier: null,
                QueuePriority: null,
                SupportedPaymentMethods: ["card"])
        ]
    };

    public static BillingOfferDto? FindOffer(string offerCode, BillingRegion region)
    {
        if (string.IsNullOrWhiteSpace(offerCode))
            return null;

        return GetOffers(region).FirstOrDefault(o =>
            string.Equals(o.Code, offerCode.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<ServiceCreditCostDto> GetServiceCosts()
    {
        var baseCosts = GetBaseServiceCosts();
        if (_serviceCostOverrides.IsEmpty) return baseCosts;

        var list = new List<ServiceCreditCostDto>(baseCosts.Count);
        foreach (var item in baseCosts)
        {
            if (_serviceCostOverrides.TryGetValue(item.OperationCode, out var customCredits))
            {
                list.Add(item with { CreditsCost = customCredits });
            }
            else
            {
                list.Add(item);
            }
        }
        return list;
    }

    private static IReadOnlyList<ServiceCreditCostDto> GetBaseServiceCosts() =>
    [
        new(
            OperationCode: "media.optimize",
            Microservice: "MediaProcessorApi",
            Endpoint: "POST /api/v1/gateway/media/media/process",
            NamePtBr: "E-commerce: otimização e pacote ZIP para marketplaces",
            NameEnUs: "E-commerce: marketplace optimization & ZIP bundle",
            NameEs419: "E-commerce: optimización y paquete ZIP para marketplaces",
            CreditsCost: 1,
            ExecutionMode: "Padrão (até 8 alterações por ciclo)",
            Notes: "Inclui miniatura otimizada e pacote ZIP pronto para anúncios."),
        new(
            OperationCode: "media.crop_gimp",
            Microservice: "MediaProcessorApi",
            Endpoint: "POST /api/v1/gateway/media/crop",
            NamePtBr: "Recorte preciso de 4 bordas + redimensionamento",
            NameEnUs: "4-edge precision crop + optional resize",
            NameEs419: "Recorte preciso de 4 bordes + redimensionamiento",
            CreditsCost: 1,
            ExecutionMode: "Padrão (até 8 alterações por ciclo)",
            Notes: "Corte simultâneo nos quatro lados com ajuste opcional de tamanho."),
        new(
            OperationCode: "converter.single",
            Microservice: "ImageConverterApi",
            Endpoint: "POST /api/v1/gateway/converter/convert",
            NamePtBr: "Troca de formato (PNG, JPG, WebP, AVIF, BMP, GIF, TIFF, TGA, ICO)",
            NameEnUs: "Format converter (PNG, JPG, WebP, AVIF, BMP, GIF, TIFF, TGA, ICO)",
            NameEs419: "Cambio de formato (PNG, JPG, WebP, AVIF, BMP, GIF, TIFF, TGA, ICO)",
            CreditsCost: 1,
            ExecutionMode: "Padrão (até 2 tentativas ou ao baixar = 1 crédito)",
            Notes: "Suporta ícones Windows .ico multi-resolução (16px até 256px). Ao baixar, desconta 1 crédito e reseta as tentativas."),
        new(
            OperationCode: "converter.batch_zip",
            Microservice: "ImageConverterApi",
            Endpoint: "POST /api/v1/gateway/converter/convert/batch",
            NamePtBr: "Pacote multi-formato em lote (ZIP)",
            NameEnUs: "Multi-format batch bundle (ZIP)",
            NameEs419: "Paquete multiformato por lotes (ZIP)",
            CreditsCost: 1,
            ExecutionMode: "Padrão (até 2 tentativas ou ao baixar = 1 crédito)",
            Notes: "Gera múltiplos formatos simultaneamente em um único arquivo ZIP."),
        new(
            OperationCode: "converter.multi_files_zip_15",
            Microservice: "ImageConverterApi",
            Endpoint: "POST /api/v1/gateway/converter/convert/multi-files",
            NamePtBr: "Múltiplos arquivos para um formato selecionado (até 15 arquivos em ZIP)",
            NameEnUs: "Multiple files to one selected format (up to 15 files in ZIP)",
            NameEs419: "Múltiples archivos a un formato seleccionado (hasta 15 archivos en ZIP)",
            CreditsCost: 2,
            ExecutionMode: "Lote até 15 arquivos (até 2 tentativas ou ao baixar = 2 créditos)",
            Notes: "Converte de 1 a 15 imagens simultaneamente para o formato escolhido e entrega em um arquivo ZIP final."),
        new(
            OperationCode: "converter.multi_files_zip_30",
            Microservice: "ImageConverterApi",
            Endpoint: "POST /api/v1/gateway/converter/convert/multi-files",
            NamePtBr: "Múltiplos arquivos para um formato selecionado (16 a 30 arquivos em ZIP)",
            NameEnUs: "Multiple files to one selected format (16 to 30 files in ZIP)",
            NameEs419: "Múltiples archivos a un formato seleccionado (16 a 30 archivos en ZIP)",
            CreditsCost: 4,
            ExecutionMode: "Lote de 16 a 30 arquivos (até 2 tentativas ou ao baixar = 4 créditos)",
            Notes: "Converte de 16 a 30 imagens simultaneamente para o formato escolhido e entrega em um arquivo ZIP final."),
        new(
            OperationCode: "ai.remove_background_local",
            Microservice: "AiImageStudioApi",
            Endpoint: "POST /api/v1/gateway/ai/ai/remove-background",
            NamePtBr: "Remover fundo com transparência real com IA",
            NameEnUs: "Transparent background removal with AI",
            NameEs419: "Quitar fondo transparente con IA",
            CreditsCost: 2,
            ExecutionMode: "IA por uso (2 créditos)",
            Notes: "Recorte neural BiRefNet com transparência real para produtos e pessoas."),
        new(
            OperationCode: "ai.contextual_background_local",
            Microservice: "AiImageStudioApi",
            Endpoint: "POST /api/v1/gateway/ai/ai/contextual-background",
            NamePtBr: "Criar cenário de estúdio com IA (Google Gemini)",
            NameEnUs: "Create custom studio scene with AI (Google Gemini)",
            NameEs419: "Crear escenario de estudio con IA (Google Gemini)",
            CreditsCost: 5,
            ExecutionMode: "IA Google Gemini (5 créditos por geração)",
            Notes: "Recorte automático BiRefNet combinado com cenário personalizado via Google Gemini."),
        new(
            OperationCode: "flyers.create",
            Microservice: "MainApi",
            Endpoint: "POST /api/v1/users/me/credits/consume",
            NamePtBr: "Flyers: Criar e finalizar flyer (mesmo sem elementos de IA)",
            NameEnUs: "Flyers: Create & finalize flyer (even without AI elements)",
            NameEs419: "Flyers: Crear y finalizar flyer (incluso sin elementos de IA)",
            CreditsCost: 2,
            ExecutionMode: "Por flyer criado (2 créditos)",
            Notes: "Desconta 2 créditos ao criar/finalizar o flyer, independentemente de utilizar recursos pagos de IA."),
        new(
            OperationCode: "ai.flyers_studio",
            Microservice: "AiImageStudioApi",
            Endpoint: "POST /api/v1/gateway/ai/ai/flyers/generate",
            NamePtBr: "Flyers & Editores: Gerar fundo, camada ou imagem com IA (Google Gemini)",
            NameEnUs: "Flyers & Editors: Generate AI background, layer or image (Google Gemini)",
            NameEs419: "Flyers y Editores: Generar fondo, capa o imagen con IA (Google Gemini)",
            CreditsCost: 5,
            ExecutionMode: "IA Google Gemini (5 créditos por geração)",
            Notes: "Geração de imagens, fundos e elementos em alta definição via Google Gemini (cobrado a cada uso e salvo automaticamente na Biblioteca)."),
        new(
            OperationCode: "media.video_thumbnail",
            Microservice: "MediaProcessorApi",
            Endpoint: "POST /api/v1/gateway/media/media/video-thumbnail",
            NamePtBr: "Extração de Capa de Vídeo (frame HD)",
            NameEnUs: "Video Cover Frame Extraction (HD)",
            NameEs419: "Extracción de Portada de Video (HD)",
            CreditsCost: 1,
            ExecutionMode: "Padrão (1 crédito)",
            Notes: "Extração de frame de vídeo em alta qualidade para composição em camadas."),
        new(
            OperationCode: "ai.social_tts_short",
            Microservice: "AiImageStudioApi",
            Endpoint: "POST /api/v1/gateway/ai/ai/social/tts",
            NamePtBr: "Social Mídia: Narração de áudio com IA (texto curto até 125 caracteres)",
            NameEnUs: "Social Media: AI voice narration (short text up to 125 chars)",
            NameEs419: "Social Media: Narración de audio con IA (texto corto hasta 125 caracteres)",
            CreditsCost: 5,
            ExecutionMode: "Plano Pago (Estúdio Pro)",
            Notes: "Vozes neurais realistas (ElevenLabs) salvas automaticamente na Biblioteca."),
        new(
            OperationCode: "ai.social_tts_block",
            Microservice: "AiImageStudioApi",
            Endpoint: "POST /api/v1/gateway/ai/ai/social/tts",
            NamePtBr: "Social Mídia: Narração ou troca de narrador com IA (a cada 250 caracteres)",
            NameEnUs: "Social Media: AI narration or voice swap (per 250 chars)",
            NameEs419: "Social Media: Narración o cambio de narrador con IA (cada 250 caracteres)",
            CreditsCost: 10,
            ExecutionMode: "Plano Pago (Estúdio Pro)",
            Notes: "Cobrado em blocos de 250 caracteres (ElevenLabs); salvo automaticamente na Biblioteca."),
        new(
            OperationCode: "ai.social_video_generate",
            Microservice: "AiImageStudioApi",
            Endpoint: "POST /api/v1/gateway/ai/ai/social/generate-video",
            NamePtBr: "Social Mídia: Geração de vídeo curto com IA (5s)",
            NameEnUs: "Social Media: Short AI video generation (5s)",
            NameEs419: "Social Media: Generación de video corto con IA (5s)",
            CreditsCost: 35,
            ExecutionMode: "Plano Pago (Estúdio Pro)",
            Notes: "Geração de clipe curto por texto salvo automaticamente na Biblioteca."),
        new(
            OperationCode: "catalog.elements_free",
            Microservice: "AiImageStudioApi",
            Endpoint: "GET /api/v1/gateway/ai/ai/stock-gallery",
            NamePtBr: "Elementos transparentes, molduras, músicas free e formatos de marketplaces",
            NameEnUs: "Transparent elements, frames, free music & marketplace formats",
            NameEs419: "Elementos transparentes, marcos, música gratis y formatos de marketplaces",
            CreditsCost: 0,
            ExecutionMode: "Gratuito",
            Notes: "Vetores/ilustrações Pixabay, trilhas Freesound/Jamendo e catálogo de portais sem consumir créditos.")
    ];
}
