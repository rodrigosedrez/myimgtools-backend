using System.Collections.Concurrent;
using Domain.Enums;
using PresetsCatalogApi.Models;

namespace PresetsCatalogApi.Services;

public interface IPortalRegistry
{
    IReadOnlyList<EcommercePortalTarget> GetAll();
    EcommercePortalTarget? GetById(Guid id);
    EcommercePortalTarget Add(CreatePortalRequest request);
    EcommercePortalTarget? Toggle(Guid id);
    bool Remove(Guid id);
}

public sealed class PortalRegistry : IPortalRegistry
{
    private readonly ConcurrentDictionary<Guid, EcommercePortalTarget> _portals = new();

    public PortalRegistry()
    {
        SeedDefaultPortals();
    }

    private void SeedDefaultPortals()
    {
        var defaults = new[]
        {
            new EcommercePortalTarget
            {
                Name = "Mercado Livre",
                Platform = EcommercePlatform.MercadoLivre,
                ReferenceUrl = "https://developers.mercadolivre.com.br",
                Notes = "Foto principal, mínimo para zoom e resolução máxima de produto."
            },
            new EcommercePortalTarget
            {
                Name = "Shopee Brasil",
                Platform = EcommercePlatform.Shopee,
                ReferenceUrl = "https://seller.shopee.com.br",
                Notes = "Capa do produto, fotos secundárias e banner de loja."
            },
            new EcommercePortalTarget
            {
                Name = "Amazon",
                Platform = EcommercePlatform.Amazon,
                ReferenceUrl = "https://sellercentral.amazon.com",
                Notes = "Imagem principal com fundo branco puro (#FFFFFF) e resolução recomendada para zoom."
            },
            new EcommercePortalTarget
            {
                Name = "Magalu Marketplace",
                Platform = EcommercePlatform.Magalu,
                ReferenceUrl = "https://marketplace.magalu.com",
                Notes = "Vitrine de produto, dimensão recomendada e limites de tamanho."
            },
            new EcommercePortalTarget
            {
                Name = "Shopify",
                Platform = EcommercePlatform.Shopify,
                ReferenceUrl = "https://help.shopify.com/en/manual/online-store/images",
                Notes = "Imagem quadrada HD de produto e banners de loja."
            },
            new EcommercePortalTarget
            {
                Name = "WooCommerce",
                Platform = EcommercePlatform.WooCommerce,
                ReferenceUrl = "https://woocommerce.com/documentation",
                Notes = "Imagem principal de catálogo e thumbnail de galeria."
            }
        };

        foreach (var portal in defaults)
            _portals[portal.Id] = portal;
    }

    public IReadOnlyList<EcommercePortalTarget> GetAll() =>
        _portals.Values.OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Name).ToList();

    public EcommercePortalTarget? GetById(Guid id) =>
        _portals.TryGetValue(id, out var portal) ? portal : null;

    public EcommercePortalTarget Add(CreatePortalRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("O nome do portal é obrigatório.", nameof(request));

        var portal = new EcommercePortalTarget
        {
            Name = request.Name.Trim(),
            Platform = request.Platform,
            ReferenceUrl = string.IsNullOrWhiteSpace(request.ReferenceUrl) ? null : request.ReferenceUrl.Trim(),
            Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            Enabled = true
        };

        _portals[portal.Id] = portal;
        return portal;
    }

    public EcommercePortalTarget? Toggle(Guid id)
    {
        if (!_portals.TryGetValue(id, out var portal))
            return null;

        portal.Enabled = !portal.Enabled;
        return portal;
    }

    public bool Remove(Guid id) => _portals.TryRemove(id, out _);
}
