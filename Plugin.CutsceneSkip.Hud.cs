using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// "Cutscene skipped" countdown card (approved prototype _scratch/prototypes/cutscene-hud.html). When Skip cutscenes
// removes a WORLD cutscene — block path (Plugin.CutsceneSkip.Block.cs, read just before Complete) or skip path
// (Plugin.CutsceneSkip.cs, read in the Play postfix) — the card counts down the whole seconds of Timeline the cutscene
// would still have run: what party members who did NOT skip are still watching. UI timelines, NPC dialogue backgrounds,
// fades 1001-1003 and the 5010060x victory poses pass through untouched and never reach it.
//
// States (each a WHOLE card behind its own ConditionalElement — fonts are fixed at build on the Menu surface, no
// DynamicFontSize there, and a Conditional must never sit INSIDE the bubble's measured child; WindowBuilder-Patterns.md):
//  1. counting: "Cutscene skipped · ends in" / ceil(seconds left), 46 px HUD accent;
//  2. at 0: empty caption / "Done" in the theme Success colour, 38 px, for 1 s, then hidden;
//  3. duration unreadable: "Cutscene skipped" / "· · ·" (30 px) for 3 s, then hidden;
//  4. layout edit with nothing live: the counting card with a sample "12" (draggable, position saved).
// Every number line has the same fixed Height (the 46 px one), so the card never changes size between states.
// A newer removed cutscene replaces the current countdown.
//
// Same card + window conventions as the Dungeon start card (Plugin.DungeonStart.Hud.cs): 240 px fixed, menu background
// pulled 45 % toward black at 0.82 alpha, theme-accent ring; HUD category, Borderless, Passive, EditModeDragOnly; the
// window EXISTS only while Skip cutscenes AND its "Show cutscene countdown on HUD" sub-switch are on; no BringToFront
// (CLAUDE.md rule 5). Placed lower (y=260 vs 150) so the two cards never overlap.
//
// Perf: the card's value lambdas run only while ShouldRender is true (a live state or layout edit). Per refresh: float
// compares on cached fields + one MathF.Ceiling; number strings come from a table built once on the first register,
// colours are struct copies off the theme — no allocation. The duration read (reflection bound once) runs once per
// removed cutscene.
public sealed partial class Plugin
{
    // Card texts are catalog keys (mt.dungeon.hud.*): _loc.T hands back the catalog instance, so polls never allocate.
    private string ChCaption()        => _loc.T("mt.dungeon.hud.cutEndsIn");
    private string ChCaptionUnknown() => _loc.T("mt.dungeon.hud.cutSkipped");
    private string ChDoneText()       => _loc.T("mt.dungeon.hud.done");
    private const string ChDotsText   = "· · ·";
    private const int    ChDoneFont   = 38;
    private const int    ChDotsFont   = 30;
    private const float  ChDoneSec    = 1f;
    private const float  ChUnknownSec = 3f;
    private const double ChMaxSec     = 600;   // longer (or ≤0) = treated as unknown
    private const int    ChSampleSec  = 12;    // layout-edit sample

    private static string[]? _chSecText;           // "0".."600", built once on the first register
    private IWindowControl? _chHud;
    private int   _chId;                           // cutscene the card is about (0 = none)
    private bool  _chKnown;                        // duration read OK → counting; else the 3 s "· · ·" card
    private float _chStart;                        // TimeNow the cutscene was removed
    private float _chEnd;                          // TimeNow it would have ended (known duration only)
    private HashSet<int>? _chFailLogged;           // "duration read failed" once per id

    private const string CutHudCfgKey = "dungeon_cutscene_hud";
    private bool _cutHudOn = true;                 // "Show cutscene countdown on HUD" (default on); read in InitCutsceneSkip

    // The window's indented sub-switch (Plugin.DungeonWindow.cs; disabled while Skip cutscenes is off). One save per click.
    private void SetCutsceneHud(bool on)
    {
        if (on == _cutHudOn) return;
        _cutHudOn = on;
        _cfg.Set<bool>(CutHudCfgKey, on);
        _cfg.Save();
        _services.Log.Info($"[Cutscene] countdown HUD {(on ? "on" : "off")}");
        if (on && _cutsceneDisable) RegisterChHud();
        else if (!on) RemoveChHud();
    }

    private void RegisterChHud()
    {
        if (_chHud != null) return;
        if (_chSecText == null)
        {
            var a = new string[(int)ChMaxSec + 1];
            for (int i = 0; i < a.Length; i++) a[i] = i.ToString();
            _chSecText = a;
        }
        float w = DsCardW + 20f;
        _chHud = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(
                Id:          "multitool.dungeon.cutscenehud",
                Title:       _loc.T("mt.window.cutsceneHud"),
                // Constant 1440p-calibrated rect: centred on the 2560 canvas, below the Dungeon start card (y=150).
                DefaultRect: new WindowRect(1280f - w / 2f, 260f, w, 0f),
                Category:    WindowCategory.HUD,
                Style:       WindowPanelStyle.Borderless)
            {
                Draggable = true, EditModeDragOnly = true, Closable = false, StartVisible = false, Passive = true,
                TitleProvider = () => _loc.T("mt.window.cutsceneHud"),
                ShouldRender = () => _cutsceneDisable && _cutHudOn
                                  && (_services.ClientState.UiState & GameUIState.Loading) == 0
                                  && (_services.Windows.IsLayoutEditing || ChHudState() != 0),
            },
            Root:    BuildChHudRoot(),
            OnClose: () => { }));
        // NOT in _windows: logout hides every _windows entry (HideAllWindows), which would leave this always-"shown" card
        // hidden for good after a relog. StopCutscene (on Dispose too) removes it.
        _chHud.SetVisible(true);      // always "shown"; ShouldRender does the real gating
    }

    private void RemoveChHud()
    {
        _chId = 0;
        if (_chHud == null) return;
        _chHud.Remove();
        _chHud = null;
    }

    // A world cutscene was just removed (cold: once per cutscene). Reads its Timeline length and (re)starts the card.
    // `start` = Play's startTime (a cutscene can start mid-timeline) → seconds left = duration - start.
    private void CutHudStart(object mgr, int id, float start, string path)
    {
        if (!_cutsceneDisable || !_cutHudOn || _chHud == null) return;
        float now = _services.Framework.TimeNow;
        // A blocked id that turned out to be in a flow is replayed for the skip path a moment later: keep the first anchor.
        if (id == _chId && now - _chStart < 1f) return;

        double dur = CutsceneDurationReader.Read(mgr, id, out var err);
        double left = dur - Math.Max(0f, start);
        bool known = err == null && dur > 0 && dur <= ChMaxSec && left > 0;
        if (!known)
        {
            err ??= dur <= 0 || dur > ChMaxSec ? $"duration {dur:0.##}s out of range (0, {ChMaxSec:0}]"
                                               : $"start {start:0.##}s is past the end ({dur:0.##}s)";
            if ((_chFailLogged ??= new HashSet<int>()).Add(id))
                _services.Log.Debug($"[Cutscene] hud id={id} duration read failed: {err}");
        }
        _services.Log.Debug(known
            ? $"[Cutscene] hud id={id} duration={dur:0.##}s left={left:0.##}s (source=cutsceneDict_→director, path={path})"
            : $"[Cutscene] hud id={id} duration=unknown (source=none, path={path})");

        _chId = id;
        _chKnown = known;
        _chStart = now;
        _chEnd = known ? now + (float)left : now;
    }

    // The skip-path session found the cutscene already over before it acted (it was not removed) → drop its card.
    private void CutHudCancel(int id)
    {
        if (_chId == id) _chId = 0;
    }

    // 0 = hidden, 1 = counting, 2 = "Done" flash, 3 = unknown duration. Pure (no state change): float compares only.
    private int ChHudState()
    {
        if (_chId == 0) return 0;
        float now = _services.Framework.TimeNow;
        if (!_chKnown) return now - _chStart < ChUnknownSec ? 3 : 0;
        if (now < _chEnd) return 1;
        return now < _chEnd + ChDoneSec ? 2 : 0;
    }

    private string ChNumberText()
    {
        if (ChHudState() != 1) return _chSecText![ChSampleSec];
        int r = (int)MathF.Ceiling(_chEnd - _services.Framework.TimeNow);
        return _chSecText![r < 1 ? 1 : r > (int)ChMaxSec ? (int)ChMaxSec : r];
    }

    private HudElement BuildChHudRoot()
    {
        Func<ColorRgba?> accent = () => _services.Theme.Colors.HudAccent;
        return new ColumnElement(new HudElement[]
        {
            // Hidden no-else Conditionals leave the layout, so only the one live card takes space.
            new ConditionalElement(() => { int s = ChHudState(); return s == 1 || (s == 0 && _services.Windows.IsLayoutEditing); },
                ChCardRow(ChCaption, ChNumberText, accent, DsNumFont)),
            new ConditionalElement(() => ChHudState() == 2,
                ChCardRow(() => string.Empty, ChDoneText, () => _services.Theme.Colors.Success, ChDoneFont)),
            new ConditionalElement(() => ChHudState() == 3,
                ChCardRow(ChCaptionUnknown, () => ChDotsText, accent, ChDotsFont)),
        }, Gap: 0.01f) { Padding = 10 };
    }

    // One whole card (row-centred), the Dungeon start card's look. Fixed Heights: caption and number lines are the same
    // size in every variant (the number line always sized for the 46 px font), so switching state never resizes the card.
    private HudElement ChCardRow(Func<string> caption, Func<string> number, Func<ColorRgba?> numberColor, int numberFont)
    {
        float inner = DsCardW - 2f * DsPadX;
        var card = new BubbleElement(new ColumnElement(new HudElement[]
        {
            new TextElement(caption, Color: () => _services.Theme.Colors.HudText, Width: inner, Align: TextAlign.Center,
                NoWrap: true, FontSize: DsCapFont) { Bold = true, Height = MathF.Round(DsCapFont * 1.4f) },
            new TextElement(number, Color: numberColor, Width: inner, Align: TextAlign.Center,
                NoWrap: true, FontSize: numberFont) { Bold = true, Height = MathF.Round(DsNumFont * 1.15f) },
        }, Gap: 2f))
        {
            FillColorFn = () => DgCardFill(DsFillA),
            OutlineColorFn = () => _services.Theme.Colors.HudAccent, OutlineWidth = 2f,
            CornerRadius = 12f, PaddingX = DsPadX, PaddingY = DsPadY, MaxWidth = DsCardW,
        };
        return new RowElement(new HudElement[] { card }, Gap: 0.01f, Justify: RowJustify.Center);
    }
}
