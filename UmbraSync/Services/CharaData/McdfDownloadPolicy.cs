using UmbraSync.API.Dto.McdfShare;

namespace UmbraSync.Services.CharaData;

public static class McdfDownloadPolicy
{
    public static bool CanSave(bool downloadBlocked, bool isOwner) => isOwner || !downloadBlocked;

    public static bool IsBlockedAfterUpload(McdfShareEntryDto? existing, bool? allowDownload)
    {
        if (allowDownload is { } allow) return !allow;
        return existing is not { Format: McdfShareFormats.EndToEnd } || existing.DownloadBlocked;
    }

    public static bool KeepsEncryption(McdfShareEntryDto? existing, bool? allowDownload)
        => allowDownload == null && existing is { Format: McdfShareFormats.EndToEnd };

    public static bool IsAllowedByDefault(McdfShareEntryDto? existing)
        => existing is { DownloadBlocked: false } && existing.AllowedIndividuals.Count + existing.AllowedSyncshells.Count > 0;
}
