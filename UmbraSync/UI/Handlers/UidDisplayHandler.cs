using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using System.Globalization;
using UmbraSync.API.Data.Extensions;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.UI.Components;
using UmbraSync.Utils;

using UmbraSync.Modules;
namespace UmbraSync.UI.Handlers;

public class UidDisplayHandler
{
    public const int MaxNoteLength = 255;

    private readonly UmbraConfigService _mareConfigService;
    private readonly MareMediator _mediator;
    private readonly PairManager _pairManager;
    private readonly ServerConfigurationManager _serverManager;
    private readonly Dictionary<string, bool> _showUidForEntry = new(StringComparer.Ordinal);
    private string _editNickEntry = string.Empty;
    private string _editUserComment = string.Empty;
    private uint? _hoveredRow;
    private bool _popupShown = false;
    private DateTime? _popupTime;
    private readonly UmbraProfileManager _profileManager;
    private readonly UiSharedService _uiSharedService;
    private DateTime _lastProfileRequestUtc = DateTime.MinValue;

    public UidDisplayHandler(MareMediator mediator, PairManager pairManager,
        ServerConfigurationManager serverManager, UmbraConfigService mareConfigService,
        UmbraProfileManager profileManager, UiSharedService uiSharedService)
    {
        _profileManager = profileManager;
        _uiSharedService = uiSharedService;
        _mediator = mediator;
        _pairManager = pairManager;
        _serverManager = serverManager;
        _mareConfigService = mareConfigService;
    }

    public (string Name, bool IsRawUid, UmbraProfileData? Profile) GetRowIdentity(Pair pair)
    {
        var profile = _mareConfigService.Current.ShowRpIdentityInPairList && _uiSharedService.Modules.IsEnabled(ModuleId.Rp)
            ? GetRpIdentity(pair)
            : null;
        var name = ResolveRowName(pair, profile);
        return (name, string.Equals(name, pair.UserData.UID, StringComparison.Ordinal), profile);
    }

    public System.Numerics.Vector4? GetRowTint(UmbraProfileData? profile)
    {
        var config = _mareConfigService.Current;
        if (profile == null || !config.TintCardsWithProfileColor) return null;
        if (UiSharedService.TryHexToVector4(profile.CardStyle.Value.AccentColor, out var accent)) return accent;
        return config.UseRpNameColors && UiSharedService.TryHexToVector4(profile.RpNameColor, out var nameColor) ? nameColor : null;
    }

    public bool MatchesFilter(Pair pair, string filter)
        => pair.UserData.AliasOrUID.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || pair.UserData.UID.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (pair.GetNote()?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
            || (pair.PlayerName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
            || (_mareConfigService.Current.ShowRpIdentityInPairList && _uiSharedService.Modules.IsEnabled(ModuleId.Rp)
                && _profileManager.TryGetKnownProfile(pair.UserData, out var profile)
                && $"{profile.RpFirstName} {profile.RpLastName}".Contains(filter, StringComparison.OrdinalIgnoreCase));

    private string ResolveRowName(Pair pair, UmbraProfileData? rpIdentity)
    {
        var name = rpIdentity == null ? null : $"{rpIdentity.RpFirstName} {rpIdentity.RpLastName}".Trim();
        // Un surnom choisi par l'utilisateur reste prioritaire.
        if (string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(_serverManager.GetNoteForUid(pair.UserData.UID)))
            name = GetDisplayName(pair).text;
        return ShowUidInsteadOfName(pair) ? GetIdentifier(pair, name) : name;
    }

    private static string GetIdentifier(Pair pair, string shownName)
    {
        var alias = pair.UserData.AliasOrUID;
        return string.Equals(alias, shownName, StringComparison.Ordinal) ? pair.UserData.UID : alias;
    }

    public void DrawRowPortrait(Pair pair, UmbraProfileData? profile, string name, System.Numerics.Vector2 pos, float size)
    {
        if (profile is { RpImageData.HasImage: true } && (pair.IsVisible || !profile.IsRpNSFW || _mareConfigService.Current.ProfilesAllowRpNsfw))
        {
            DrawMiniAvatar(profile, name, pos, size);
            return;
        }

        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(pos, pos + new System.Numerics.Vector2(size), ImGui.GetColorU32(UiSharedService.ThemeFrameBg), size * 0.3f);
        var initials = UiSharedService.GetInitials(name);
        bool hasInitials = initials.Length > 0;
        using var font = ImRaii.PushFont(UiBuilder.IconFont, !hasInitials);
        var glyph = hasInitials ? initials : FontAwesomeIcon.User.ToIconString();
        var color = pair.IsOnline ? UiSharedService.ThemeNavText : ImGuiColors.DalamudGrey3;
        float fontSize = size * 0.42f;
        var glyphSize = ImGui.CalcTextSize(glyph) * (fontSize / ImGui.GetFontSize());
        dl.AddText(ImGui.GetFont(), fontSize, pos + (new System.Numerics.Vector2(size) - glyphSize) / 2f, ImGui.GetColorU32(color), glyph);
    }

    public float DrawPairText(string id, Pair pair, string name, float maxWidth, System.Numerics.Vector4 color)
    {
        var start = ImGui.GetCursorScreenPos();
        if (!string.Equals(_editNickEntry, pair.UserData.UID, StringComparison.Ordinal))
        {
            var shownText = UiSharedService.TruncateToWidth(name, maxWidth);
            bool truncated = !string.Equals(shownText, name, StringComparison.Ordinal);
            using (ImRaii.PushColor(ImGuiCol.Text, color))
                ImGui.TextUnformatted(shownText);
            float nameWidth = ImGui.GetItemRectSize().X;
            uint row = ImGui.GetID(id);

            UiSharedService.ShowHandOnHover();
            if (ImGui.IsItemHovered())
            {
                if (_hoveredRow != row)
                {
                    _popupTime = DateTime.UtcNow.AddSeconds(_mareConfigService.Current.ProfileDelay);
                }

                _hoveredRow = row;

                if (_popupTime > DateTime.UtcNow || !_mareConfigService.Current.ProfilesShow)
                {
                    // Build tooltip; prepend last-seen when player is offline or not visible
                    string tooltip = string.Format(CultureInfo.CurrentCulture, Loc.Get("UidDisplay.Tooltip.Main"), pair.UserData.AliasOrUID);

                    if (!pair.IsOnline || !pair.IsVisible)
                    {
                        var lastSeen = _serverManager.GetNameForUid(pair.UserData.UID);
                        if (!string.IsNullOrEmpty(lastSeen))
                        {
                            tooltip = string.Format(CultureInfo.CurrentCulture, Loc.Get("UidDisplay.Tooltip.LastSeenPrefix"), lastSeen) + Environment.NewLine + tooltip;
                        }
                    }

                    if (truncated) tooltip = name + Environment.NewLine + tooltip;
                    UiSharedService.AttachToolTip(tooltip);
                }
                else if (_popupTime < DateTime.UtcNow && !_popupShown)
                {
                    _popupShown = true;
                    _mediator.Publish(new ProfilePopoutToggle(pair));
                }
            }
            else
            {
                if (_hoveredRow == row)
                {
                    _mediator.Publish(new ProfilePopoutToggle(null));
                    _hoveredRow = null;
                    _popupShown = false;
                }
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                var prevState = string.Equals(name, pair.UserData.UID, StringComparison.Ordinal);
                if (_showUidForEntry.ContainsKey(pair.UserData.UID))
                {
                    prevState = _showUidForEntry[pair.UserData.UID];
                }
                _showUidForEntry[pair.UserData.UID] = !prevState;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                var nickEntryPair = _pairManager.DirectPairs.Find(p => string.Equals(p.UserData.UID, _editNickEntry, StringComparison.Ordinal));
                nickEntryPair?.SetNote(_editUserComment);
                _editUserComment = pair.GetNote() ?? string.Empty;
                _editNickEntry = pair.UserData.UID;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Middle))
            {
                _mediator.Publish(new ProfileOpenStandaloneMessage(pair));
            }

            if (pair.OtherPermissions.IsPaused())
            {
                var suffix = Loc.Get("UidDisplay.PausedByOther");
                var spacing = ImGui.GetStyle().ItemSpacing.X;
                if (nameWidth + spacing + ImGui.CalcTextSize(suffix).X <= maxWidth)
                {
                    ImGui.SetCursorScreenPos(new System.Numerics.Vector2(start.X + nameWidth + spacing, start.Y));
                    UiSharedService.ColorText(suffix, ImGuiColors.DalamudGrey);
                    nameWidth += spacing + ImGui.CalcTextSize(suffix).X;
                }
            }

            return nameWidth;
        }
        else
        {
            // Keep edit box aligned with the row's text line.
            ImGui.SetCursorScreenPos(start with { Y = start.Y - ImGui.GetStyle().FramePadding.Y });

            ImGui.SetNextItemWidth(maxWidth);
            if (ImGui.InputTextWithHint("##" + pair.UserData.UID, Loc.Get("UidDisplay.EditPlaceholder"), ref _editUserComment, MaxNoteLength, ImGuiInputTextFlags.EnterReturnsTrue))
            {
                _serverManager.SetNoteForUid(pair.UserData.UID, _editUserComment);
                _serverManager.SaveNotes();
                _editNickEntry = string.Empty;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _editNickEntry = string.Empty;
            }
            UiSharedService.AttachToolTip(Loc.Get("UidDisplay.EditTooltip"));
            return maxWidth;
        }
    }

    private UmbraProfileData? GetRpIdentity(Pair pair)
    {
        if (_profileManager.TryGetKnownProfile(pair.UserData, out var known))
            return known;

        // Pour les paires visibles seulement, et au rythme d'une requête toutes les demi-secondes :
        // la liste se remplit peu à peu sans produire de rafale à l'ouverture.
        if (pair.IsVisible && DateTime.UtcNow - _lastProfileRequestUtc > TimeSpan.FromMilliseconds(500))
        {
            _lastProfileRequestUtc = DateTime.UtcNow;
            _profileManager.GetUmbraProfile(pair.UserData);
        }

        return null;
    }

    private void DrawMiniAvatar(UmbraProfileData profile, string rpName, System.Numerics.Vector2 pos, float size)
    {
        var dl = ImGui.GetWindowDrawList();
        var rounding = size * 0.3f;
        var max = pos + new System.Numerics.Vector2(size);
        var color = !string.IsNullOrEmpty(profile.RpNameColor) && _mareConfigService.Current.UseRpNameColors
            ? UiSharedService.HexToVector4(profile.RpNameColor)
            : UiSharedService.AccentColor;

        var texture = _uiSharedService.ProfileTextures.GetTexture(profile.RpImageData);

        if (texture != null && texture.Handle != IntPtr.Zero)
        {
            dl.AddImageRounded(texture.Handle, pos, max, System.Numerics.Vector2.Zero, System.Numerics.Vector2.One,
                ImGui.GetColorU32(System.Numerics.Vector4.One), rounding);
        }
        else
        {
            dl.AddRectFilled(pos, max, ImGui.GetColorU32(color with { W = 0.2f }), rounding);
            var initials = UiSharedService.GetInitials(rpName);
            if (initials.Length > 0)
            {
                var textSize = ImGui.CalcTextSize(initials);
                dl.AddText(pos + (new System.Numerics.Vector2(size) - textSize) / 2f, ImGui.GetColorU32(color with { W = 0.9f }), initials);
            }
        }

        dl.AddRect(pos, max, ImGui.GetColorU32(color with { W = 0.5f }), rounding, ImDrawFlags.None, 1f);
    }

    // Tri des listes : linguistique, insensible à la casse et aux accents (« Abéhys » avec les A).
    public static StringComparer NameComparer { get; } =
        StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace);

    // Nom tel qu'affiché dans les listes, sans la bascule temporaire vers l'UID : une ligne
    // ne doit pas changer de place quand on clique dessus pour voir l'UID.
    public string GetSortName(Pair pair) => GetDisplayName(pair).text;

    private (bool isUid, string text) GetDisplayName(Pair pair)
    {
        var textIsUid = true;
        string? playerText = _serverManager.GetNoteForUid(pair.UserData.UID);
        if (playerText != null)
        {
            if (string.IsNullOrEmpty(playerText))
            {
                playerText = pair.UserData.AliasOrUID;
            }
            else
            {
                textIsUid = false;
            }
        }
        else
        {
            playerText = pair.UserData.AliasOrUID;
        }

        if (_mareConfigService.Current.ShowCharacterNames && textIsUid && pair.IsOnline && pair.IsVisible)
        {
            var name = pair.PlayerName;
            if (name != null)
            {
                playerText = name;
                textIsUid = false;
                var note = pair.GetNote();
                if (note != null)
                {
                    playerText = note;
                }
            }
        }

        return (textIsUid, playerText);
    }

    internal void Clear()
    {
        _editNickEntry = string.Empty;
        _editUserComment = string.Empty;
    }

    internal void OpenProfile(Pair entry)
    {
        _mediator.Publish(new ProfileOpenStandaloneMessage(entry));
    }

    internal void OpenAnalysis(Pair entry)
    {
        _mediator.Publish(new OpenPairAnalysisWindow(entry));
    }

    private bool ShowUidInsteadOfName(Pair pair)
    {
        if (_showUidForEntry.TryGetValue(pair.UserData.UID, out var showUidInsteadOfName))
        {
            return showUidInsteadOfName;
        }

        return false;
    }
}