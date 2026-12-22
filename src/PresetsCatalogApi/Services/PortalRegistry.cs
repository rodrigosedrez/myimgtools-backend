using System.Collections.Concurrent;
using System.Text.Json;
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
    int RemoveByName(string name);
}

public sealed class PortalRegistry : IPortalRegistry
{
    private readonly ConcurrentDictionary<Guid, EcommercePortalTarget> _portals = new();
    private readonly string? _storagePath;
    private readonly object _fileLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public PortalRegistry() : this(storagePath: null)
    {
    }

    public PortalRegistry(string? storagePath)
    {
        _storagePath = string.IsNullOrWhiteSpace(storagePath) ? null : storagePath.Trim();
        if (!TryLoadFromDisk())
        {
            SeedDefaultPortals();
            TrySaveToDisk();
        }
    }

    private bool TryLoadFromDisk()
    {
        if (string.IsNullOrEmpty(_storagePath))
            return false;
        try
        {
            if (!File.Exists(_storagePath))
                return false;
            var raw = File.ReadAllText(_storagePath);
            var list = JsonSerializer.Deserialize<List<EcommercePortalTarget>>(raw, JsonOpts);
            if (list is null)
                return false;
            foreach (var p in list)
                _portals[p.Id] = p;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void TrySaveToDisk()
    {
        if (string.IsNullOrEmpty(_storagePath))
            return;
        lock (_fileLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_storagePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(_portals.Values.OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Name).ToList(), JsonOpts);
                File.WriteAllText(_storagePath, json);
            }
            catch
            {
                // Mantém em memória se o filesystem for somente leitura
            }
        }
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
        TrySaveToDisk();
        return portal;
    }

    public EcommercePortalTarget? Toggle(Guid id)
    {
        if (!_portals.TryGetValue(id, out var portal))
            return null;

        portal.Enabled = !portal.Enabled;
        TrySaveToDisk();
        return portal;
    }

    public bool Remove(Guid id)
    {
        var removed = _portals.TryRemove(id, out _);
        if (removed) TrySaveToDisk();
        return removed;
    }

    public int RemoveByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        var target = name.Trim();
        var ids = _portals.Values
            .Where(p => string.Equals(p.Name.Trim(), target, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Id)
            .ToList();
        var count = 0;
        foreach (var id in ids)
        {
            if (_portals.TryRemove(id, out _)) count++;
        }
        if (count > 0) TrySaveToDisk();
        return count;
    }
}
