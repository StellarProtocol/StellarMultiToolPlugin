using System;
using System.Diagnostics;
using System.Globalization;

namespace Stellar.MultiTool;

// Dungeon tool, CUTSCENES panel — "Skip cutscenes" (ported from Experiment 41c1dad, block path validated in game there).
// Research + design: Knowledge Base\Cutscene-Skip.md.
//
// v4 (2026-12-15): every CutsceneManager.Play call is classified (CutsceneBlockPatch.Classify):
//  - BLOCK (plain world cutscenes): a Play PREFIX stops it before anything renders; next tick the plugin replays the
//    end path itself (OnCutscenePlay event + Complete(id)) — Plugin.CutsceneSkip.Block.cs. A bare block would leave no
//    CutScenePlayEnd notify, no ON_FINISH_CUTSCENE (TargetAutoCutScene goals) and hung flows / waiters.
//  - SKIP (EPFlow cutscenes, CutsceneTable PlayerSyncType≠0 / EndSyncActorType rows, no table row, or the block path
//    unavailable = "fallback"): the v3 path below — let it START and end it through the game's own Skip(id).
//  - UI-PASS (ZUiTimelineDisplay timelines, EPFlow dialogue backgrounds) / EXCLUDED (fades 1001-1003, victory 5010060x):
//    untouched.
//
// The v3 SKIP path — TWO paths, one owner per cutscene:
//  1. MAIN — Harmony postfix on CutsceneManager.Play(int,float) (CutscenePlayPatch.cs). The sink records the id and
//     the next plugin tick calls CutsceneManager.Skip(id) (or, for a cutscene inside an EP flow, the native skip
//     button's flow branch: talk_option CloseOptionView() + Z.EPFlowBridge.SkipAllFlow(), sent ONCE — repeating it
//     could skip the NEXT flow). Then, for a normal cutscene, Skip(id) is re-issued EVERY FRAME (CutscenePlayPatch frame
//     skipper — a lazily installed postfix on CutsceneManager.Update) while IsLoadingOrRunning(id): Skip does nothing
//     while the cutscene is still loading (test 2026-12-15: id=1066 needed 4 calls at 0.3 s spacing, ~1.05 s, and was
//     visible between load-done and the next retry), so it must land on the first frame after the load. Gives up 2 s
//     after the load finished (8 s if it never reports loaded). Flow cutscenes keep the 0.3 s Skip(id) retry.
//  2. SECONDARY — the Lua wrapper on GetVM('cutscene').OnPlayCutscene (C# fires ON_PLAY_CUTSCENE →
//     lua_event_bridge.lua:363, which re-fetches the VM on every event). It is the only place that knows isInFlow +
//     skipType, so it parks "id inFlow skipType canSkip" in _G.__stellarMtCutPlay for path 1 to read. It also arms a
//     Lua timer that takes over (old SkipCutScene/SkipAllFlow loop) only if path 1 has NOT claimed the id within
//     ~0.5 s — i.e. the patch failed to apply or Play is not the entry point for that cutscene.
//  Shared latch: _G.__stellarMtCutClaim = id (C# owns) or -id (Lua owns). Each side checks it before acting, so a
//  cutscene is never skipped by both. All on the main thread (Post / Lua timers), so no races.
//  ⚠️ MultiTool-specific: every Lua name here is `__stellarMtCut…` (Experiment used `__stellarCut…`) and the Lua timer
//  key is stellar_mt_cutscene_skip, so another plugin's copy of this feature can never read OUR claim as its own (and
//  then skip the cutscene a second time) or stop our timer. The cutscene VM wrappers chain like the dungeon ones: each
//  install wraps whatever OnPlayCutscene / OnStopCutscene is current and calls through. Harmony = MultiTool's own
//  IHarmonyHost id ("cutscene").
//
// WHY THE OLD VERSION DID NOTHING (diagnosis 2026-12-15, no logs survived): the wrapper's install success was
// latched in a C# bool (_cutsceneInstalled = true right after a DoString that swallows errors and that early-returns
// when Z.UIMgr / Z.VMMgr are missing) and that bool was never reset. Any install attempt that ran before the cutscene
// VM existed, or a Lua re-init (game.lua UnInit → Z.VMMgr.UnInit, relog / character switch), left the game with NO
// wrapper and the plugin convinced it was installed — so it never retried and never logged. Now: the install guard
// lives ONLY on the VM table, success is read back (_G.__stellarMtCutOk), and it is re-verified on every scene change.
//
// Never skipped (both paths, logged path=excluded): generic black fades 1001-1003 (scene transitions rely on them)
// and the result-screen victory pose 50100601 (party) / 50100602 (solo) — CutsceneTable "多人结算"/"单人结算",
// played via Z.UITimelineDisplay by hero_dungeon_settled_window_vm.lua:92 (playTimeLine), union_vm.lua:2280 and
// trialroad_vm.lua:238. Skipping it left the camera behind the character on the Victory screen (test 2026-12-15).
//
// Perf (Plugin-Performance-Rules.md): the Play postfix is O(1); reflection bound once into delegates; the skip driver
// rides the plugin Update tick (cached delegate, no allocation) only while a cutscene is being ended, and the frame
// skipper's idle cost is one static compare per frame; the 1 Hz tick exists only while the toggle is ON and does one native
// string read (log drain) once installed. Lua: the install function is compiled ONCE into _G.__stellarMtCutInstall;
// later applies are a one-line call (re-defined only if it comes back nil).
public sealed partial class Plugin
{
    private const string CutsceneCfgKey = "dungeon_cutscene_skip";
    private const string CutLogGlobal   = "__stellarMtCutLog";
    private const float  CutWaitLuaSec  = 0.3f;   // wait this long for the Lua play info (isInFlow) before acting without it
    private const float  CutGiveUpSec   = 2f;     // after the cutscene finished loading (still running → give up)
    private const float  CutLoadCapSec  = 8f;     // after the first skip call, if it never reports loaded
    private const float  CutRetrySec    = 0.3f;   // tick-side Skip(id) retry for flow cutscenes

    // Excluded ids live in CutsceneBlockPatch.Classify (the Lua keep-table in Plugin.CutsceneSkip.Lua.cs lists the same ids).

    private bool _cutsceneDisable;           // "Skip cutscenes" (config dungeon_cutscene_skip, default off)
    private IDisposable? _cutsceneTick;      // 1 Hz while ON: patch install retry, Lua install/verify, log drain
    private HarmonyLib.Harmony? _cutHarmony;
    private bool _cutLuaOk;                  // Lua wrapper verified on the CURRENT VM table (reset on scene change)
    private bool _cutLuaReported, _cutPatchReported, _cutSceneHooked;

    // Skip driver state (one cutscene at a time; a newer Play supersedes).
    private Action<float>? _cutDriverFn;     // cached → subscribing never allocates a new delegate
    private bool _cutDriverOn;               // subscribed to Framework.Update (only while a cutscene is being ended)
    private object? _cutMgr;
    private int _cutId, _cutTicks, _cutTries, _cutLastHits;
    private int _cutClearClaimId;            // superseded id whose C# claim the next driver tick releases
    private float _cutStartSec, _cutPlaySec, _cutIssuedSec, _cutRetrySec, _cutLoadedSec;
    private long _cutStartTs;                // Stopwatch, for the ms in the outcome line (frame timestamps share it)
    private bool _cutIssued, _cutClaimed, _cutFlow, _cutFrameReported;
    private string _cutReason = "";          // why this cutscene took the Skip path (Classify literal)
    private Func<object, int, float, bool>? _cutBlockSinkFn;

    private void InitCutsceneSkip()
    {
        _cutsceneDisable = _cfg.Get<bool>(CutsceneCfgKey, false);
        _cutHudOn        = _cfg.Get<bool>(CutHudCfgKey, true);
        if (_cutsceneDisable) StartCutscene();
    }

    private void DisposeCutsceneSkip()
    {
        // Leave the Lua wrapper installed but OFF (pass-through) without touching the persisted config.
        StopCutscene();
    }

    private void SetCutsceneDisable(bool on)
    {
        if (on == _cutsceneDisable) return;
        _cutsceneDisable = on;
        _cfg.Set<bool>(CutsceneCfgKey, on);
        _cfg.Save();
        _services.Log.Info($"[Cutscene] skip cutscenes {(on ? "on" : "off")}");
        if (on) StartCutscene(); else StopCutscene();
    }

    private void StartCutscene()
    {
        _cutLuaOk = _cutLuaReported = _cutPatchReported = false;
        if (!_cutSceneHooked)
        {
            _services.ClientState.SceneChanged += OnCutsceneSceneChanged;
            _services.ClientState.Logout += OnCutsceneLogout;
            _cutSceneHooked = true;
        }
        CutscenePlayPatch.Sink = OnCutscenePlay;
        CutsceneBlockPatch.BlockSink = _cutBlockSinkFn ??= new Func<object, int, float, bool>(OnCutsceneBlocked);
        // Patched in an earlier ON period (it stays installed; OFF only clears the sinks) → still report it once.
        if (CutscenePlayPatch.Installed) LogCutHooks(already: true);
        if (_cutHudOn) RegisterChHud();   // the countdown card also needs its HUD sub-switch (Plugin.CutsceneSkip.Hud.cs)
        CutsceneTick();   // try right away (patch + Lua if ready); the tick keeps retrying what could not apply yet
        _cutsceneTick ??= _services.Framework.Every(TimeSpan.FromSeconds(1), CutsceneTick);
    }

    private void StopCutscene()
    {
        CutscenePlayPatch.Sink = null;
        CutsceneBlockPatch.BlockSink = null;
        if (_cutQCount > 0) CutQueueDrain();   // already-blocked cutscenes must still be completed (not inside Play here)
        _cutsceneTick?.Dispose();
        _cutsceneTick = null;
        if (_cutSceneHooked)
        {
            try { _services.ClientState.SceneChanged -= OnCutsceneSceneChanged; } catch { }
            try { _services.ClientState.Logout -= OnCutsceneLogout; } catch { }
            _cutSceneHooked = false;
        }
        EndCutSession(null);
        if (_services.Lua.Ready) _services.Lua.DoString(CutCallChunk(false, false));   // no-op if never defined
        _cutLuaOk = false;
        RemoveChHud();   // the countdown card exists only while the toggle is on (Plugin.CutsceneSkip.Hud.cs)
    }

    // A scene change / relog may come with a re-initialised Lua VM table → re-verify the wrapper on the next tick.
    private void OnCutsceneSceneChanged(string? _) => _cutLuaOk = false;
    private void OnCutsceneLogout() => _cutLuaOk = false;

    private void CutsceneTick()
    {
        if (!_cutsceneDisable) return;
        CutReleaseBlockClaim();

        if (!CutscenePlayPatch.Installed && !CutscenePlayPatch.Failed)
        {
            var err = CutscenePlayPatch.Install(_cutHarmony ??= _services.Harmony.Create("cutscene"));
            if (err == null)
            {
                LogCutHooks(already: false);
                _cutLuaOk = false;   // re-apply Lua with harmony=true so its fallback waits for our claim
            }
            else if (!_cutPatchReported || CutscenePlayPatch.Failed)
            {
                _cutPatchReported = true;
                _services.Log.Info("[Cutscene] harmony patch CutsceneManager.Play applied=false (" + err + ")" +
                                   (CutscenePlayPatch.Failed ? " — Lua path only" : " — retrying"));
            }
        }

        if (!_services.Lua.Ready) return;
        if (!_cutLuaOk) ApplyCutsceneLua();
        if (!_cutLuaOk) return;

        var log = _services.Lua.ReadGlobalString(CutLogGlobal);
        if (log == null) return;
        _services.Lua.DoString("rawset(_G,'" + CutLogGlobal + "',nil)");
        foreach (var line in log.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            _services.Log.Info("[Cutscene] " + line);
    }

    // Calls the compiled-once install function; defines it first only if it is missing. Success is READ BACK.
    private void ApplyCutsceneLua()
    {
        var call = CutCallChunk(true, CutscenePlayPatch.Installed);
        _services.Lua.DoString(call);
        if (!_services.Lua.TryReadGlobalBool("__stellarMtCutHasFn", out var hasFn) || !hasFn)
        {
            _services.Lua.DoString(CutsceneDefineChunk);
            _services.Lua.DoString(call);
        }
        _cutLuaOk = _services.Lua.TryReadGlobalBool("__stellarMtCutOk", out var ok) && ok;
        if (_cutLuaOk || !_cutLuaReported)
        {
            _cutLuaReported = true;
            _services.Log.Info($"[Cutscene] lua wrapper installed={_cutLuaOk} (harmony={CutscenePlayPatch.Installed})");
        }
    }

    private static string CutCallChunk(bool on, bool harmony) =>
        "local f=rawget(_G,'__stellarMtCutInstall') rawset(_G,'__stellarMtCutHasFn',f and true or nil) local ok=false " +
        "if f then local s,r=pcall(f," + (on ? "true" : "false") + "," + (harmony ? "true" : "false") +
        ") ok=s and r==true end rawset(_G,'__stellarMtCutOk',ok or nil)";

    // ── Main path: the Play postfix sink + the skip driver (plugin tick) + the frame skipper (CutscenePlayPatch) ──────

    // Called INSIDE CutsceneManager.Play (game thread). O(1): record + schedule; the first skip happens a tick later so
    // Play's own tail (afterPlay, ON_PLAY_CUTSCENE) has run before we end it.
    private void OnCutscenePlay(object mgr, int id, float start)
    {
        if (!_cutsceneDisable) return;
        // The block prefix already decided (and, for BLOCK, queued the completion); without it classify here (no block).
        if (!CutsceneBlockPatch.TakeDecision(id, out var path, out var reason))
            path = CutsceneBlockPatch.Classify(id, false, out reason);
        if (path == CutPath.Block) return;   // Plugin.CutsceneSkip.Block.cs completes it next tick
        if (path != CutPath.Skip)
        {
            // Debug: fires for every wardrobe pose / gacha / NPC dialogue background — noise at Info.
            _services.Log.Debug($"[Cutscene] play id={id} start={start:0.##} " +
                               $"path={(path == CutPath.UiPass ? "ui-pass" : "excluded")} reason={reason} " +
                               $"canSkip(table)={CutsceneBlockPatch.CanSkipText(id)}");
            // UI pass: claim it so the Lua fallback timer leaves it alone (fades / victory are in the Lua keep-table).
            if (path == CutPath.UiPass) CutEnqueue(null, id, start);
            return;
        }
        if (_cutId != 0 && _cutId != id)
        {
            // No Lua from inside Play (it may itself be running under a Lua->C# call): the next driver tick releases the claim.
            _services.Log.Info($"[Cutscene] id={_cutId} superseded by id={id}");
            if (_cutClaimed) _cutClearClaimId = _cutId;
        }
        CutscenePlayPatch.ArmFrameSkip(null, 0);   // the frame skipper only ever works on the current session's id
        _cutMgr = mgr;
        _cutId = id;
        _cutTicks = _cutTries = _cutLastHits = 0;
        _cutIssued = _cutClaimed = _cutFlow = false;
        _cutReason = reason;
        _cutPlaySec = start;
        _cutStartSec = _services.Framework.TimeNow;
        _cutStartTs = Stopwatch.GetTimestamp();
        _cutLoadedSec = 0f;
        CutHudStart(mgr, id, start, "skip");   // cold, guarded; Play has run → the desc + director are live
        if (!_cutDriverOn)
        {
            // Every plugin tick while a cutscene is being ended (≤ plugin rate; unsubscribed by EndCutSession).
            _cutDriverFn ??= new Action<float>(CutDriverUpdate);
            _services.Framework.Update += _cutDriverFn;
            _cutDriverOn = true;
        }
    }

    private void CutDriverUpdate(float _) => CutDriverTick();

    private void CutDriverTick()
    {
        if (_cutClearClaimId != 0) { ReleaseCutClaim(_cutClearClaimId); _cutClearClaimId = 0; }
        int id = _cutId;
        var mgr = _cutMgr;
        if (id == 0 || mgr == null) { EndCutSession(null); return; }
        if (!_cutsceneDisable) { EndCutSession(null); return; }
        float now = _services.Framework.TimeNow;
        _cutTicks++;

        bool running;
        try { running = CutscenePlayPatch.FrameEndedTs == 0 && CutscenePlayPatch.IsLoadingOrRunning!(mgr, id); }
        catch (Exception ex) { EndCutSession($"id={id} IsLoadingOrRunning failed: {ex.Message}"); return; }

        if (!_cutIssued)
        {
            if (!running) { CutHudCancel(id); EndCutSession($"play id={id} start={_cutPlaySec:0.##} path=skip reason={_cutReason} action=none (ended before the skip)"); return; }
            TryFirstCutSkip(id, mgr, now);   // may just keep waiting (≤ CutWaitLuaSec) for the Lua info
            return;
        }

        if (!running)
        {
            long endTs = CutscenePlayPatch.FrameEndedTs != 0 ? CutscenePlayPatch.FrameEndedTs : Stopwatch.GetTimestamp();
            long runTs = CutscenePlayPatch.FrameRunningTs;
            string loaded = runTs != 0 ? $" (loaded at {CutMs(runTs)} ms)" : "";
            EndCutSession($"id={id} ended after {_cutTries + CutscenePlayPatch.FrameCalls} skip call(s), {CutMs(endTs)} ms" +
                          $"{loaded} [frame calls {CutscenePlayPatch.FrameCalls}]");
            return;
        }

        // Loaded yet? The frame skipper records it; without it, ask here (one native call per tick, only while pending).
        if (_cutLoadedSec == 0f)
        {
            bool loadedNow = CutscenePlayPatch.FrameRunningTs != 0;
            if (!loadedNow && CutscenePlayPatch.IsRunning != null)
            {
                try { loadedNow = CutscenePlayPatch.IsRunning(mgr, id); } catch { }
            }
            if (loadedNow) _cutLoadedSec = now;
        }
        if ((_cutLoadedSec != 0f && now - _cutLoadedSec > CutGiveUpSec) || now - _cutIssuedSec > CutLoadCapSec)
        {
            string inCut = CutscenePlayPatch.InCutscene != null ? CutscenePlayPatch.InCutscene(mgr).ToString() : "?";
            string cur   = CutscenePlayPatch.CurrentId != null ? CutscenePlayPatch.CurrentId(mgr).ToString(CultureInfo.InvariantCulture) : "?";
            EndCutSession($"id={id} giving up after {_cutTries + CutscenePlayPatch.FrameCalls} skip call(s), " +
                          $"loaded={(_cutLoadedSec != 0f)} (InCutscene={inCut} current={cur})");
            return;
        }

        if (_cutFlow)
        {
            // Flow: SkipAllFlow was sent once; later retries are Skip(id), every ~0.3 s (unchanged from v2).
            if (now - _cutRetrySec >= CutRetrySec) { _cutRetrySec = now; IssueCutSkip(id, mgr); }
            return;
        }
        // Normal cutscene: the frame skipper retries every frame. Fallback — skip from THIS tick every tick if it is not
        // armed (patch unavailable / it threw) or has not run since the last tick (Update not reaching the patch).
        int hits = CutscenePlayPatch.FrameHits;
        bool frameAlive = CutscenePlayPatch.FrameArmed && (hits != _cutLastHits || _cutTicks < 3);
        _cutLastHits = hits;
        if (!frameAlive) IssueCutSkip(id, mgr);
    }

    private int CutMs(long ts) => (int)((ts - _cutStartTs) * 1000L / Stopwatch.Frequency);

    // First action for a cutscene: read the Lua play info (isInFlow, skipType, canSkip), respect a Lua claim, claim it,
    // then skip. Returns false while waiting (≤ CutWaitLuaSec) for the Lua info to appear.
    private bool TryFirstCutSkip(int id, object mgr, float now)
    {
        string inFlow = "?", skipType = "?", canSkip = "?";
        bool haveInfo = false;
        var info = _services.Lua.ReadGlobalString("__stellarMtCutPlay");   // "id inFlow skipType canSkip" (Lua wrapper)
        if (info != null)
        {
            var p = info.Split(' ');
            if (p.Length >= 4 && p[0] == id.ToString(CultureInfo.InvariantCulture))
            {
                haveInfo = true;
                inFlow = p[1]; skipType = p[2]; canSkip = p[3];
            }
        }
        if (!haveInfo && _cutLuaOk && now - _cutStartSec < CutWaitLuaSec) return false;

        if (_services.Lua.TryReadGlobalNumber("__stellarMtCutClaim", out var claim) && (int)claim == -id)
        {
            EndCutSession($"play id={id} start={_cutPlaySec:0.##} path=lua (Lua took it before the harmony path)", clearClaim: false);
            return true;
        }

        _cutFlow = inFlow == "1";
        _cutIssued = true;
        _cutIssuedSec = now;
        _cutTicks = 0;   // the frame-skipper liveness grace counts from the first skip call
        _cutRetrySec = now;
        _cutClaimed = _services.Lua.Ready;
        string claimLua = "rawset(_G,'__stellarMtCutClaim'," + id.ToString(CultureInfo.InvariantCulture) + ") rawset(_G,'__stellarMtCutPlay',nil)";
        _services.Log.Info($"[Cutscene] play id={id} start={_cutPlaySec:0.##} path=skip reason={_cutReason} " +
                           $"canSkip(table)={canSkip} inFlow={inFlow} skipType={skipType} action={(_cutFlow ? "flow" : "skip")}" +
                           (haveInfo ? "" : " (no lua info)"));
        if (_cutFlow)
        {
            // The native Skip button's in-flow branch (quest_task_btns_com.lua doSkip), sent exactly ONCE.
            _cutTries++;
            _services.Lua.DoString(claimLua + " pcall(function() local t=(Z.VMMgr.GetVM)('talk_option') " +
                                   "if t and t.CloseOptionView then (t.CloseOptionView)() end (Z.EPFlowBridge.SkipAllFlow)() end)");
        }
        else
        {
            if (_cutClaimed) _services.Lua.DoString(claimLua);
            IssueCutSkip(id, mgr);
            if (_cutId == id) ArmCutFrameSkip(id, mgr);   // then every frame until it is gone (Skip may have failed → ended)
        }
        return true;
    }

    private void IssueCutSkip(int id, object mgr)
    {
        _cutTries++;
        try { CutscenePlayPatch.Skip!(mgr, id); }
        catch (Exception ex) { EndCutSession($"id={id} Skip failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    // Lazily patches CutsceneManager.Update on the first normal skip, then arms it for this id. Reports the patch once.
    private void ArmCutFrameSkip(int id, object mgr)
    {
        if (!CutscenePlayPatch.FrameInstalled && !CutscenePlayPatch.FrameFailed && _cutHarmony != null)
        {
            var err = CutscenePlayPatch.EnsureFramePatch(_cutHarmony);
            _services.Log.Info("[Cutscene] frame skipper (CutsceneManager.Update postfix) applied=" +
                               (err == null ? "true" : "false (" + err + ") — skipping from the plugin tick instead"));
            _cutFrameReported = true;
        }
        else if (!_cutFrameReported && CutscenePlayPatch.FrameFailed)
        {
            _cutFrameReported = true;
            _services.Log.Info("[Cutscene] frame skipper unavailable — skipping from the plugin tick instead");
        }
        if (CutscenePlayPatch.FrameInstalled) CutscenePlayPatch.ArmFrameSkip(mgr, id);
    }

    // Ends the current session (log line optional). Releases the C# claim so a later play of the same id starts clean.
    private void EndCutSession(string? line, bool clearClaim = true)
    {
        if (line != null) _services.Log.Info("[Cutscene] " + line);
        if (clearClaim && _cutClaimed) ReleaseCutClaim(_cutId);
        CutscenePlayPatch.ArmFrameSkip(null, 0);
        _cutId = 0;
        _cutMgr = null;
        _cutClaimed = _cutIssued = false;
        if (_cutDriverOn && _cutDriverFn != null)
        {
            try { _services.Framework.Update -= _cutDriverFn; } catch { }   // safe from inside its own callback
            _cutDriverOn = false;
        }
    }
}
