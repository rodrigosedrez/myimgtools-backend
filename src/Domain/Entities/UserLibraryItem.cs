using Domain.Common;

namespace Domain.Entities;

public class UserLibraryItem : EntityBase
{
    public Guid UserAccountId { get; private set; }
    public string Category { get; private set; } = string.Empty;
    public string FolderName { get; private set; } = string.Empty;
    public string SubFolder { get; private set; } = string.Empty;
    public string Title { get; private set; } = string.Empty;
    public string OperationType { get; private set; } = string.Empty;
    public string ChangeDetails { get; private set; } = string.Empty;
    public string SourceService { get; private set; } = "media";
    public string ThumbnailStorageKey { get; private set; } = string.Empty;
    public string AssetStorageKey { get; private set; } = string.Empty;
    public string AssetFileName { get; private set; } = string.Empty;
    public string AssetContentType { get; private set; } = "image/png";
    public bool IsEcommerceKit { get; private set; }
    public int? Width { get; private set; }
    public int? Height { get; private set; }
    public DateTime? ExpiresAtUtc { get; private set; }
    public string OwnerHash { get; private set; } = string.Empty;
    public string ContentHash { get; private set; } = string.Empty;

    private UserLibraryItem() { }

    public UserLibraryItem(
        Guid userAccountId,
        string category,
        string folderName,
        string subFolder,
        string title,
        string operationType,
        string changeDetails,
        string sourceService,
        string thumbnailStorageKey,
        string assetStorageKey,
        string assetFileName,
        string assetContentType,
        bool isEcommerceKit,
        int? width,
        int? height,
        DateTime? expiresAtUtc,
        string ownerHash = "",
        string contentHash = "")
    {
        if (userAccountId == Guid.Empty)
            throw new ArgumentException("UserAccountId é obrigatório.", nameof(userAccountId));
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Title é obrigatório.", nameof(title));
        if (string.IsNullOrWhiteSpace(assetStorageKey))
            throw new ArgumentException("AssetStorageKey é obrigatório.", nameof(assetStorageKey));

        UserAccountId = userAccountId;
        Category = string.IsNullOrWhiteSpace(category) ? "general" : category.Trim().ToLowerInvariant();
        FolderName = string.IsNullOrWhiteSpace(folderName) ? "Geral" : folderName.Trim();
        SubFolder = string.IsNullOrWhiteSpace(subFolder) ? "Projetos" : subFolder.Trim();
        Title = title.Trim();
        OperationType = string.IsNullOrWhiteSpace(operationType) ? "edit" : operationType.Trim();
        ChangeDetails = string.IsNullOrWhiteSpace(changeDetails) ? "Alteração salva na biblioteca" : changeDetails.Trim();
        SourceService = string.IsNullOrWhiteSpace(sourceService) ? "media" : sourceService.Trim().ToLowerInvariant();
        ThumbnailStorageKey = string.IsNullOrWhiteSpace(thumbnailStorageKey) ? assetStorageKey.Trim() : thumbnailStorageKey.Trim();
        AssetStorageKey = assetStorageKey.Trim();
        AssetFileName = string.IsNullOrWhiteSpace(assetFileName) ? "asset" : assetFileName.Trim();
        AssetContentType = string.IsNullOrWhiteSpace(assetContentType) ? "application/octet-stream" : assetContentType.Trim();
        IsEcommerceKit = isEcommerceKit;
        Width = width;
        Height = height;
        ExpiresAtUtc = expiresAtUtc;
        OwnerHash = ownerHash?.Trim() ?? string.Empty;
        ContentHash = contentHash?.Trim() ?? string.Empty;
    }

    public void SetIntegrityHashes(string ownerHash, string contentHash)
    {
        OwnerHash = ownerHash?.Trim() ?? string.Empty;
        ContentHash = contentHash?.Trim() ?? string.Empty;
    }

    public void ReassignOwner(Guid newUserAccountId, string newOwnerHash, string newContentHash, bool removeExpiration)
    {
        if (newUserAccountId == Guid.Empty)
            throw new ArgumentException("Novo UserAccountId inválido.", nameof(newUserAccountId));

        UserAccountId = newUserAccountId;
        OwnerHash = newOwnerHash?.Trim() ?? string.Empty;
        ContentHash = newContentHash?.Trim() ?? string.Empty;
        if (removeExpiration)
            ExpiresAtUtc = null;
        MarkAsUpdated();
    }

    public bool IsExpired(DateTime utcNow) => ExpiresAtUtc.HasValue && ExpiresAtUtc.Value <= utcNow;
}
