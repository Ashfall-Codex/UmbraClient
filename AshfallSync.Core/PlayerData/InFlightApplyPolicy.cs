namespace UmbraSync.PlayerData.Handlers;

public static class InFlightApplyPolicy
{
    public static bool IsDuplicate(bool sameDataInFlight, bool forced, bool modReapplyPending,
        bool unlessAlreadyApplying, bool inFlightCoversFullApply, bool inFlightCancelled)
    {
        if (!sameDataInFlight || modReapplyPending) return false;
        if (!forced) return true;
        return unlessAlreadyApplying && inFlightCoversFullApply && !inFlightCancelled;
    }
}
