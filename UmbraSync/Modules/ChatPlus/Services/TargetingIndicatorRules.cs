namespace UmbraSync.Modules.ChatPlus.Services;

public static class TargetingIndicatorRules
{
    public const int FirstOtherPlayerIndex = 2;
    public const int PlayerIndexEnd = 200;
    public const int PlayerIndexStep = 2;
    private const uint NoEntityId = 0xE0000000;

    public static bool IsRealPlayer(int objectIndex, uint entityId, bool isPlayerKind)
        => isPlayerKind
           && objectIndex is >= 0 and < PlayerIndexEnd
           && entityId is not (0 or NoEntityId or uint.MaxValue);

    public static bool IsWatching(int objectIndex, uint entityId, bool isPlayerKind, ulong targetId, ulong selfId)
        => objectIndex != 0
           && IsRealPlayer(objectIndex, entityId, isPlayerKind)
           && selfId is not (0 or NoEntityId)
           && targetId == selfId;
}
