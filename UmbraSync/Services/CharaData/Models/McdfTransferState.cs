namespace UmbraSync.Services.CharaData.Models;

public enum McdfTransferKind
{
    Upload,
    Download,
    Apply,
    Generate,
}

public enum McdfTransferStep
{
    Preparing,
    Transferring,
    Finishing,
    Completed,
}

public sealed record McdfTransferState(McdfTransferKind Kind, McdfTransferStep Step, string Name, long Transferred = 0, long Total = 0)
{
    public float? Fraction => Step is McdfTransferStep.Preparing or McdfTransferStep.Transferring && Total > 0 ? Math.Clamp(Transferred / (float)Total, 0f, 1f) : null;
}
