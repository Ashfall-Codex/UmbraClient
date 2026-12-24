namespace UmbraSync.Modules.Housing.Services;

public static class StageNpcLimits
{
    public const int MaxPublished = 32;
    public const int MaxReceived = 32;
    public const int CrowdedCount = 15;
    public const int MaxActions = 64;
    public const int MaxPathPoints = 128;
    public const int MaxTimelineIds = 64;
    public const int MaxCustomizeBytes = 64;
    public const int MaxEquipmentPieces = 32;
    public const int MaxPoseKeyLength = 128;
    public const int MaxEntryBytes = 512 * 1024;
    public const int MaxBlockBytes = 8 * 1024 * 1024;
    public const int MaxFiles = 8192;
    public const long WarnModBytes = 200L << 20;
    public const long MaxModBytes = 512L << 20;
    public const long MaxDownloadBytes = MaxModBytes + (8L << 20);
    public const float MaxDistance = 100f;
    public const float MaxCoordinate = 100_000f;
}
