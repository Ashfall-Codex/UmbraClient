using Dalamud.Interface.Utility.Raii;
using System.Text;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services.CharaData.Models;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private static string GetWorldDataTooltipText(PoseEntryExtended poseEntry)
    {
        if (!poseEntry.HasWorldData) return Loc.Get("CharaDataHub.WorldDataTooltip.None");
        return poseEntry.WorldDataDescriptor;
    }


    private void GposeMetaInfoAction(Action<CharaDataMetaInfoExtendedDto?> gposeActionDraw, string actionDescription, CharaDataMetaInfoExtendedDto? dto, bool hasValidGposeTarget, bool isSpawning)
    {
        StringBuilder sb = new StringBuilder();

        sb.AppendLine(actionDescription);
        bool isDisabled = false;

        void AddErrorStart()
        {
            sb.Append(UiSharedService.TooltipSeparator);
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.ActionCannotExecute"));
        }

        if (dto == null)
        {
            if (!isDisabled) AddErrorStart();
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.Error.NoMetaInfo"));
            isDisabled = true;
        }
        if (!dto?.CanBeDownloaded ?? false)
        {
            if (!isDisabled) AddErrorStart();
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.Error.NotDownloadable"));
            isDisabled = true;
        }
        if (!_uiSharedService.IsInGpose)
        {
            if (!isDisabled) AddErrorStart();
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.Error.RequiresGpose"));
            isDisabled = true;
        }
        if (!hasValidGposeTarget && !isSpawning)
        {
            if (!isDisabled) AddErrorStart();
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.Error.RequiresTarget"));
            isDisabled = true;
        }
        if (isSpawning && !_charaDataManager.BrioAvailable)
        {
            if (!isDisabled) AddErrorStart();
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.Error.RequiresBrio"));
            isDisabled = true;
        }

        using (ImRaii.Group())
        {
            using var dis = ImRaii.Disabled(isDisabled);
            gposeActionDraw.Invoke(dto);
        }
        if (sb.Length > 0)
        {
            UiSharedService.AttachToolTip(sb.ToString());
        }
    }

    private float GposePoseAction(Func<float, float> poseActionDraw, string poseDescription, bool hasValidGposeTarget, float start)
    {
        StringBuilder sb = new StringBuilder();

        sb.AppendLine(poseDescription);
        bool isDisabled = false;

        void AddErrorStart()
        {
            sb.Append(UiSharedService.TooltipSeparator);
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.ActionCannotExecute"));
        }

        if (!_uiSharedService.IsInGpose)
        {
            if (!isDisabled) AddErrorStart();
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.Error.RequiresGpose"));
            isDisabled = true;
        }
        if (!hasValidGposeTarget)
        {
            if (!isDisabled) AddErrorStart();
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.Error.RequiresTarget"));
            isDisabled = true;
        }
        if (!_charaDataManager.BrioAvailable)
        {
            if (!isDisabled) AddErrorStart();
            sb.AppendLine(Loc.Get("CharaDataHub.Gpose.Error.RequiresBrio"));
            isDisabled = true;
        }

        float result;
        using (ImRaii.Group())
        {
            using var dis = ImRaii.Disabled(isDisabled);
            result = poseActionDraw.Invoke(start);
        }
        if (sb.Length > 0)
        {
            UiSharedService.AttachToolTip(sb.ToString());
        }

        return result;
    }

    private void SetWindowSizeConstraints(bool compact = false)
    {
        SizeConstraints = new()
        {
            MinimumSize = new(compact ? 400 + SideRail.ExpandedWidth : 1000, 500),
            MaximumSize = new(compact ? 400 + SideRail.ExpandedWidth : 1600, 2000)
        };
    }

}