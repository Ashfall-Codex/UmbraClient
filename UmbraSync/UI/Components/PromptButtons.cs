using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Runtime.InteropServices;
using UmbraSync.Localization;

namespace UmbraSync.UI.Components;

public enum PromptAnswer
{
    None,
    Block,
    Decline,
    Accept,
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct PromptButton(PromptAnswer Answer, string Label, FontAwesomeIcon Icon, bool IsEnabled = true, string? Tooltip = null);

public static class PromptButtons
{
    private const float Gap = 8f;

    public static PromptButton[] ForRequest(bool canBlock = true)
    {
        var decline = new PromptButton(PromptAnswer.Decline, Loc.Get("CompactUi.Notifications.Decline"), FontAwesomeIcon.Times);
        var accept = new PromptButton(PromptAnswer.Accept, Loc.Get("CompactUi.Notifications.Accept"), FontAwesomeIcon.Check);
        return canBlock
            ? [new PromptButton(PromptAnswer.Block, Loc.Get("AutoDetect.Block"), FontAwesomeIcon.Ban, Tooltip: Loc.Get("AutoDetect.Block.Tooltip")), decline, accept]
            : [decline, accept];
    }

    public static PromptButton[] ForOffer(string acceptLabel, FontAwesomeIcon acceptIcon, bool canAccept = true) =>
    [
        new PromptButton(PromptAnswer.Decline, Loc.Get("Arrival.Later"), FontAwesomeIcon.Times),
        new PromptButton(PromptAnswer.Accept, acceptLabel, acceptIcon, canAccept),
    ];

    public static float Measure(PromptButton[] buttons, float available) => Measure(buttons, HasRoomForIcons(buttons, available));

    public static PromptAnswer Draw(PromptButton[] buttons, float available)
    {
        bool withIcons = HasRoomForIcons(buttons, available);
        var answer = PromptAnswer.None;
        for (int i = 0; i < buttons.Length; i++)
        {
            var button = buttons[i];
            if (i > 0) ImGui.SameLine(0f, Gap * ImGuiHelpers.GlobalScale);
            using (ImRaii.Disabled(!button.IsEnabled))
            {
                if (CapsuleButton.DrawInline(button.Label, withIcons ? button.Icon : null, RoleOf(button.Answer))) answer = button.Answer;
            }
            if (button.Tooltip != null) UiSharedService.AttachToolTip(button.Tooltip);
        }
        return answer;
    }

    private static bool HasRoomForIcons(PromptButton[] buttons, float available) => Measure(buttons, withIcons: true) <= available;

    private static float Measure(PromptButton[] buttons, bool withIcons)
        => buttons.Sum(button => CapsuleButton.MeasureWidth(button.Label, withIcons ? button.Icon : null))
            + Gap * ImGuiHelpers.GlobalScale * (buttons.Length - 1);

    private static CapsuleButtonRole RoleOf(PromptAnswer answer) => answer switch
    {
        PromptAnswer.Accept => CapsuleButtonRole.Confirm,
        PromptAnswer.Decline => CapsuleButtonRole.Destructive,
        PromptAnswer.Block => CapsuleButtonRole.Blocking,
        _ => CapsuleButtonRole.Normal,
    };
}
