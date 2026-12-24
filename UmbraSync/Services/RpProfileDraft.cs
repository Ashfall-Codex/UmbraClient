using UmbraSync.API.Data.Enum;
using UmbraSync.API.Dto.User;

namespace UmbraSync.Services;

public sealed record RpProfileDraft
{
    public string Description { get; init; } = string.Empty;
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Age { get; init; } = string.Empty;
    public string Race { get; init; } = string.Empty;
    public string Ethnicity { get; init; } = string.Empty;
    public string Height { get; init; } = string.Empty;
    public string Build { get; init; } = string.Empty;
    public string Residence { get; init; } = string.Empty;
    public string Occupation { get; init; } = string.Empty;
    public string Affiliation { get; init; } = string.Empty;
    public string Alignment { get; init; } = string.Empty;
    public string AdditionalInfo { get; init; } = string.Empty;
    public string NameColor { get; init; } = string.Empty;
    public string CustomFields { get; init; } = string.Empty;
    public ProfileCardStyle CardStyle { get; init; } = ProfileCardStyle.Default;
    public bool IsNsfw { get; init; }
    public ushort ChatIcon { get; init; }
    public byte Level { get; init; }
    public RpProfileVisibility Visibility { get; init; } = RpProfileVisibility.PairsAndSyncshell;

    public UserProfileDto WriteChanges(UserProfileDto target, RpProfileDraft loaded, UserProfileDto onServer, IReadOnlyList<RpProfileDraft>? unconfirmed = null)
    {
        bool isNew = !onServer.RpVisibility.HasValue;
        RpProfileDraft[] known = [loaded, .. unconfirmed ?? []];

        bool Changed<T>(Func<RpProfileDraft, T> field)
            => isNew || Array.Exists(known, d => !EqualityComparer<T>.Default.Equals(field(d), field(this)));

        string? Text(Func<RpProfileDraft, string> field) => Changed(field) ? field(this) : null;

        return target with
        {
            RpDescription = Text(d => d.Description),
            RpFirstName = Text(d => d.FirstName),
            RpLastName = Text(d => d.LastName),
            RpTitle = Text(d => d.Title),
            RpAge = Text(d => d.Age),
            RpRace = Text(d => d.Race),
            RpEthnicity = Text(d => d.Ethnicity),
            RpHeight = Text(d => d.Height),
            RpBuild = Text(d => d.Build),
            RpResidence = Text(d => d.Residence),
            RpOccupation = Text(d => d.Occupation),
            RpAffiliation = Text(d => d.Affiliation),
            RpAlignment = Text(d => d.Alignment),
            RpAdditionalInfo = Text(d => d.AdditionalInfo),
            RpNameColor = Text(d => d.NameColor),
            RpCustomFields = Changed(d => d.CustomFields) || string.IsNullOrEmpty(onServer.RpCustomFields) ? CustomFields : null,
            RpCardStyle = Changed(d => d.CardStyle) ? CardStyle.Serialize() : null,
            IsRpNSFW = Changed(d => d.IsNsfw) ? IsNsfw : null,
            ChatIcon = Changed(d => d.ChatIcon) || onServer.ChatIcon is null or 0 ? ChatIcon : null,
            RpLevel = Changed(d => d.Level) || onServer.RpLevel is null or 0 ? Level : null,
            RpVisibility = Changed(d => d.Visibility) ? Visibility : null,
        };
    }
}
