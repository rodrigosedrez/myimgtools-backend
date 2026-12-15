namespace MainApi.Security;

public static class OAuth2Scopes
{
    public const string MediaRead = "media.read";
    public const string MediaWrite = "media.write";
    public const string PresetsRead = "presets.read";
    public const string PresetsWrite = "presets.write";
    public const string JobsRead = "jobs.read";
    public const string JobsWrite = "jobs.write";
    public const string ImagesRead = "images.read";
    public const string ImagesWrite = "images.write";
    public const string UsersManage = "users.manage";

    public static readonly string[] All =
    [
        MediaRead,
        MediaWrite,
        PresetsRead,
        PresetsWrite,
        JobsRead,
        JobsWrite,
        ImagesRead,
        ImagesWrite,
        UsersManage
    ];

    public static readonly string[] StandardUserScopes =
    [
        MediaRead,
        MediaWrite,
        PresetsRead,
        JobsRead,
        JobsWrite,
        ImagesRead,
        ImagesWrite
    ];
}
