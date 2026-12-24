using UmbraSync.API.Dto.McdfShare;

namespace UmbraSync.Services.CharaData;

public static class McdfUploadHeader
{
    public static McdfShareUploadRequestDto WithoutContent(McdfShareUploadRequestDto request) => new()
    {
        ShareId = request.ShareId,
        Description = request.Description,
        CipherData = [],
        Nonce = request.Nonce,
        Salt = request.Salt,
        Tag = request.Tag,
        ExpiresAtUtc = request.ExpiresAtUtc,
        AllowedIndividuals = request.AllowedIndividuals,
        AllowedSyncshells = request.AllowedSyncshells,
        Format = request.Format,
        Envelopes = request.Envelopes,
        DownloadBlocked = request.DownloadBlocked,
    };
}
