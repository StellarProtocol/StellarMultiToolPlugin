using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// UI for the Game UI tool (mechanism: Plugin.RewardPopup.cs). Built to the approved prototype (option A,
// _scratch\prototypes\multitool-reward-popup-placement.html), then renamed from "Daily Rewards" to the generic
// "Game UI" so later game-UI tweaks (more popup auto-closes…) land here as extra sections: a "Game UI Tweaks" hub card (last)
// + this window = ToolHeader (icon, title, live "N tweak(s) on"/"All off"), one MONTHLY CARD REWARD panel (muted
// description + a ToggleElement switch left of "Close it automatically"), a WARDROBE panel of the same shape
// (Plugin.WardrobeMerge.cs), then a full-width Neutral "Close". The window auto-sizes (height 0), so no height tuning.
// The window id "multitool.dailyrewards", config key and icon file keep their old names so saved state survives.
public sealed partial class Plugin
{
    private IWindowControl _rewardPopupWindow = null!;

    private static byte[]? GameUiIconPng() => CachedPng("icon-gameui.png");

    private HudElement BuildRewardPopupRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(GameUiIconPng, "mt.tool.gameui", GameUiStatus()),
        SectionPanel(L("mt.gameui.reward"), null,
            new TextElement(L("mt.gameui.reward.desc"), Color: () => MutedColor()),
            // Switch LEFT of the label (prototype): the shared capsule row (Plugin.InviteAccept.cs InviteToggleRow =
            // ToggleElement + label, Gap 6, the Band Mute "Enable" pattern). One save per click (SetAutoCloseRewardPopup).
            InviteToggleRow("mt.gameui.reward.toggle", () => AutoCloseRewardPopup, SetAutoCloseRewardPopup)),
        // Game UI tweak #2 (Plugin.WardrobeMerge.cs): same panel shape — muted description + switch row.
        SectionPanel(L("mt.gameui.wardrobe"), null,
            new TextElement(L("mt.gameui.wardrobe.desc"), Color: () => MutedColor()),
            InviteToggleRow("mt.gameui.wardrobe.toggle", () => WardrobeMergeTabs, SetWardrobeMergeTabs)),
        NeutralButton(L("mt.common.close"), () => _rewardPopupWindow.SetVisible(false)),
    }, Gap: 8f);

    // Number of Game UI tweaks switched on. A new tweak adds its own `+ (flag ? 1 : 0)` term here, and
    // GameUiTweakText below grows with it.
    private int GameUiTweaksOn() => (_rpOn ? 1 : 0) + (_wmOn ? 1 : 0);

    // Label for the on-count, rebuilt only when the count or the language changes: the status Funcs are polled every
    // refresh, so nothing is built per poll. 0 = "All off" (muted); 1 = "1 tweak on"; N>1 = "N tweaks on" (green).
    private LocByInt? _gameUiTweakText;

    private string GameUiTweakText(int n) => (_gameUiTweakText ??= new LocByInt(k =>
            k == 0 ? _loc.T("mt.gameui.allOff") : k == 1 ? _loc.T("mt.gameui.one") : _loc.TFormat("mt.gameui.many", k)))
        .Get(_langGen, n);

    // Shared by the hub card and the window header (same wording + colour in both places).
    private HudElement GameUiStatus() => new TextElement(
        () => GameUiTweakText(GameUiTweaksOn()),
        Color: () => GameUiTweaksOn() > 0 ? StatusOn : MutedColor(), NoWrap: true);
}
