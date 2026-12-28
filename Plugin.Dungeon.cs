using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// Dungeon tool — four "get through a dungeon faster" switches, ported from the Experiment plugin (fix/raid-perf 41c1dad,
// validated in game there) and contributed by EGYN. UI: the "Dungeon" hub card + window (Plugin.DungeonWindow.cs,
// approved prototype _scratch\prototypes\multitool-dungeon.html).
//   • Show Leave button immediately / Auto leave dungeon (+ delay) — Lua wrappers on the result window's VM
//     (Plugin.DungeonLeave.cs).
//   • Skip start countdown screen — an OpenView wrapper + a small HUD countdown card (Plugin.DungeonStart*.cs).
//   • Skip cutscenes — Harmony block/skip paths on CutsceneManager.Play + a "Cutscene skipped" HUD card
//     (Plugin.CutsceneSkip*.cs, CutsceneBlockPatch.cs, CutscenePlayPatch.cs). Research: Knowledge Base\Cutscene-Skip.md.
//
// ⚠️ COEXISTENCE with the Experiment plugin. Experiment keeps "Suppress Dungeon Result Screen", which wraps the SAME
// game Lua (Z.UIMgr.OpenView and the hero_dungeon_settled_window VM's OpenHeroView). So every Lua flag, install guard and
// global this tool writes uses the `__stellarMt…` prefix (Experiment uses `__stellar…`): neither plugin ever sees the
// other's guard as "already installed". Every wrapper captures whatever function is installed AT THAT MOMENT and calls
// through to it, so the install order of the two plugins does not matter — both chains stay intact. Harmony: MultiTool's
// own IHarmonyHost id. The four features were removed from Experiment at the same time, so nothing is skipped twice.
//
// Config keys (all default off except the HUD sub-switch): dungeon_instant_leave, dungeon_auto_leave,
// dungeon_auto_leave_delay (0..10 s, default 3), dungeon_start_skip, dungeon_cutscene_skip, dungeon_cutscene_hud (on).
public sealed partial class Plugin
{
    private IWindowControl _dungeonWindow = null!;

    // Persisted-on reactivation: Z.UIMgr / the settlement VM may not exist at construction (title screen). The leave
    // options and the start skip retry their install every ~2 s until Lua is ready, then stop. Off = no poll.
    private IDisposable? _dgRetry;

    // The delay slider fires Set on every drag frame: the value applies live, the config is saved ONCE ~0.5 s after the
    // drag settles (Plugin-Performance-Rules.md §5; MultiTool-Plugin.md §4.1 "one Save per user action").
    private IDisposable? _dgSaveTick;
    private float _dgSaveAt;

    private static byte[]? DungeonIconPng() => CachedPng("icon-dungeon.png");

    private void InitDungeon()
    {
        InitDungeonLeave();
        InitDungeonStart();
        InitCutsceneSkip();
        _dungeonWindow = RegisterWindow("multitool.dungeon", "mt.window.dungeon", 9, BuildDungeonRoot());
        if (DgNeedsApply && !_services.Lua.Ready) StartDgRetry();
    }

    // Anything persisted-on that needs Lua state applied (the Leave options, the start-countdown skip). Skip cutscenes
    // has its own 1 Hz install/verify tick (Plugin.CutsceneSkip.cs).
    private bool DgNeedsApply => LeaveOptionsOn || _startSkip;

    private void DisposeDungeon()
    {
        StopDgRetry();
        FlushDgDelaySave();
        DisposeDungeonLeave();
        DisposeDungeonStart();
        DisposeCutsceneSkip();
    }

    private void StartDgRetry()
    {
        if (_dgRetry != null) return;
        _dgRetry = _services.Framework.Every(TimeSpan.FromSeconds(2), () =>
        {
            if (!DgNeedsApply) { StopDgRetry(); return; }   // everything toggled off while waiting
            if (!_services.Lua.Ready) return;               // pre-login: Z.UIMgr not wired; keep waiting
            if (LeaveOptionsOn) SetLeaveFlags();            // Leave wrappers + flags (Plugin.DungeonLeave.cs)
            if (_startSkip) SetStartSkipFlag(true);         // start-countdown OpenView wrapper (Plugin.DungeonStart.cs)
            StopDgRetry();                                  // one apply after Lua is ready installs all
        });
    }

    private void StopDgRetry()
    {
        _dgRetry?.Dispose();   // safe to dispose from within its own callback
        _dgRetry = null;
    }

    private void ScheduleDgDelaySave()
    {
        _dgSaveAt = _services.Framework.TimeNow + 0.5f;
        _dgSaveTick ??= _services.Framework.Every(TimeSpan.FromMilliseconds(250), () =>
        {
            if (_services.Framework.TimeNow >= _dgSaveAt) FlushDgDelaySave();
        });
    }

    private void FlushDgDelaySave()
    {
        if (_dgSaveTick == null) return;
        _dgSaveTick.Dispose();
        _dgSaveTick = null;
        _cfg.Save();
    }

    // ── status (hub card + window header) ─────────────────────────────────────────────────────────────────────────
    // N = the four main switches (the HUD sub-switch is a display option, not counted — approved prototype).
    // Auto leave counts only while effective: it needs Show Leave ON (AutoLeaveOn, Plugin.DungeonLeave.cs).
    private int DungeonOnCount() =>
        (_instantLeave ? 1 : 0) + (AutoLeaveOn ? 1 : 0) + (_startSkip ? 1 : 0) + (_cutsceneDisable ? 1 : 0);

    // Rebuilt only when the count or the language changes (status Funcs are polled every refresh).
    private LocByInt? _dungeonStatusText;

    private string DungeonStatusText(int n) => (_dungeonStatusText ??= new LocByInt(k =>
            k == 0 ? _loc.T("mt.dungeon.allOff") : _loc.TFormat("mt.dungeon.on", k)))
        .Get(_langGen, n);

    private HudElement DungeonStatus() => new TextElement(
        () => DungeonStatusText(DungeonOnCount()),
        Color: () => DungeonOnCount() > 0 ? StatusOn : MutedColor(), NoWrap: true);

    // ── shared HUD card look (Plugin.DungeonStart.Hud.cs + Plugin.CutsceneSkip.Hud.cs) ─────────────────────────────
    // Same family as the Raid Manager countdown card: a rounded dark translucent bubble with a 2 px theme-accent ring, a
    // bold caption and a big bold number. Fixed 240 px width so the number never resizes the card.
    private const float DsCardW   = 240f;
    private const float DsPadX    = 16f;
    private const float DsPadY    = 8f;
    private const int   DsCapFont = 15;
    private const int   DsNumFont = 46;
    private const float DsFillA   = 0.82f;
    private static readonly ColorRgba DgBlack = new(0f, 0f, 0f, 1f);

    // The card fill: the theme's menu background pulled 45 % toward black (Raid Manager countdown card recipe), alpha as
    // given. Struct maths on theme fields → theme-live with no allocation. (Copied from Experiment's MechCardFill.)
    private ColorRgba DgCardFill(float alpha) => Mix(Menu.MenuBackground, DgBlack, 0.45f) with { A = alpha };
}
