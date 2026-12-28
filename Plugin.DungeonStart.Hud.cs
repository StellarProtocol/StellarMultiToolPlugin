using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// The small top-centre countdown card that replaces the full-screen start countdown while "Skip start countdown screen"
// is on (Plugin.DungeonStart.cs). Same family as the Raid Manager countdown card / the on-me alert card: a rounded dark
// translucent BubbleElement (theme menu background pulled 45 % toward black) with a theme-accent ring, a bold caption and
// a big bold number in the HUD accent. At 0 (or when the state reaches Playing first) the number reads "Start!" in the
// theme Success colour for 1 s, then the card hides.
//
// Remaining time = the game's own maths (HeroDungeonVM.GetReadyStateTime, hero_dungeon_main_vm.lua:527-536):
//   max(ReadyStateTime - (floor(serverNowMs / 1000) - flowInfo.readyTime), 0)   — all in whole seconds.
// "now" is IPluginServices.CombatSnapshot.ServerNowMs (framework clock, same Unix-ms domain as the game's
// Z.ServerTime:GetServerTime(); never reflect into ZServerTime — Server-Clock-and-Ping-HUD.md). 0 = not synced → hidden.
//
// HUD window conventions (Experiment / Raid Manager HUDs; ported from Experiment 41c1dad): Category HUD, Borderless,
// Passive (never eats game input), Draggable only in layout edit (EditModeDragOnly), shown in layout edit with a sample
// "5" so it can be placed. The window EXISTS only while the toggle is on (removed when off, re-registered with the same
// id → saved position comes back), because the layout editor lists every non-removed EditModeDragOnly window. No BringToFront (CLAUDE.md rule 5).
//
// Per-refresh cost: integer maths on cached fields; the number string comes from a table built once, colours are struct
// copies off the theme — no allocation.
public sealed partial class Plugin
{
    // Card geometry + fill are shared with the cutscene card (Plugin.Dungeon.cs: DsCardW 240 px FIXED, so "5" / "Start!"
    // never resize the card). Caption and "Start!" are catalog strings: _loc.T hands back the catalog's own instance, so
    // the polled Funcs never allocate.
    private string DsCaption()   => _loc.T("mt.dungeon.hud.startsIn");
    private string DsStartText() => _loc.T("mt.dungeon.hud.start");

    private static readonly string[] DsSecText = BuildDsSecText();   // "0".."99", built once
    private static string[] BuildDsSecText()
    {
        var a = new string[100];
        for (int i = 0; i < a.Length; i++) a[i] = i.ToString();
        return a;
    }

    private IWindowControl? _dsHud;
    private float _dsStartUntil;     // TimeNow deadline of the 1 s "Start!" flash (0 = never)
    private long  _dsStartLatch;     // readyTime the flash already fired for (one flash per Ready phase)

    private void RegisterDsHud()
    {
        float w = DsCardW + 20f;
        _dsHud = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(
                Id:          "multitool.dungeon.starthud",
                Title:       _loc.T("mt.window.dungeonStartHud"),
                // Constant 1440p-calibrated rect: centred on the 2560 canvas, near the top (never ScreenWidth-derived).
                DefaultRect: new WindowRect(1280f - w / 2f, 150f, w, 0f),
                Category:    WindowCategory.HUD,
                Style:       WindowPanelStyle.Borderless)
            {
                Draggable = true, EditModeDragOnly = true, Closable = false, StartVisible = false, Passive = true,
                TitleProvider = () => _loc.T("mt.window.dungeonStartHud"),
                ShouldRender = () => _startSkip
                                  && (_services.ClientState.UiState & GameUIState.Loading) == 0
                                  && (_services.Windows.IsLayoutEditing || DsHudLive()),
            },
            Root:    BuildDsHudRoot(),
            OnClose: () => { }));
        // NOT in _windows: logout hides every _windows entry (HideAllWindows), which would leave this always-"shown" card
        // hidden for good after a relog. DisposeDungeon removes it (RemoveDsHud).
        _dsHud.SetVisible(true);      // always "shown"; ShouldRender does the real gating
    }

    private void RemoveDsHud()
    {
        if (_dsHud == null) return;
        _dsHud.Remove();
        _dsHud = null;
    }

    // Whole seconds left in Ready, the game's formula; -1 = unknown (no server time yet / no readyTime).
    private int DsRemain()
    {
        long ms = _services.CombatSnapshot.ServerNowMs;
        if (ms <= 0 || _dsReadyTime <= 0) return -1;
        long r = _dsRst - (ms / 1000 - _dsReadyTime);
        return r <= 0 ? 0 : r > 99 ? 99 : (int)r;
    }

    private bool DsStartFlash => _services.Framework.TimeNow < _dsStartUntil;

    // Flash "Start!" once per Ready phase (keyed on its readyTime): from our own count reaching 0 OR the poll seeing Playing.
    private void DsFireStart()
    {
        if (_dsReadyTime <= 0 || _dsStartLatch == _dsReadyTime) return;
        _dsStartLatch = _dsReadyTime;
        _dsStartUntil = _services.Framework.TimeNow + 1f;
    }

    // Counting down in Ready, or inside the 1 s "Start!" flash.
    private bool DsHudLive()
    {
        if (_dsState == 2)
        {
            int r = DsRemain();
            if (r > 0) return true;
            if (r == 0) DsFireStart();
        }
        return DsStartFlash;
    }

    private string DsCaptionText() => DsStartFlash ? string.Empty : DsCaption();

    private string DsNumberText()
    {
        if (DsStartFlash) return DsStartText();
        int r = _dsState == 2 ? DsRemain() : -1;
        return DsSecText[r >= 0 ? r : 5];   // 5 = layout-edit sample
    }

    private ColorRgba? DsNumberColor() => DsStartFlash ? _services.Theme.Colors.Success : _services.Theme.Colors.HudAccent;

    private HudElement BuildDsHudRoot()
    {
        float inner = DsCardW - 2f * DsPadX;
        var card = new BubbleElement(new ColumnElement(new HudElement[]
        {
            // Fixed Height on both lines: the blank caption during "Start!" keeps the card's height.
            new TextElement(DsCaptionText, Color: () => _services.Theme.Colors.HudText, Width: inner, Align: TextAlign.Center,
                NoWrap: true, FontSize: DsCapFont) { Bold = true, Height = MathF.Round(DsCapFont * 1.4f) },
            new TextElement(DsNumberText, Color: DsNumberColor, Width: inner, Align: TextAlign.Center,
                NoWrap: true, FontSize: DsNumFont) { Bold = true, Height = MathF.Round(DsNumFont * 1.15f) },
        }, Gap: 2f))
        {
            FillColorFn = () => DgCardFill(DsFillA),
            OutlineColorFn = () => _services.Theme.Colors.HudAccent, OutlineWidth = 2f,
            CornerRadius = 12f, PaddingX = DsPadX, PaddingY = DsPadY, MaxWidth = DsCardW,
        };
        return new ColumnElement(new HudElement[]
        {
            new RowElement(new HudElement[] { card }, Gap: 0.01f, Justify: RowJustify.Center),
        }, Gap: 0.01f) { Padding = 10 };
    }
}
