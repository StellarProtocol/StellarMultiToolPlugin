using System;
using Stellar.Abstractions.Domain;

namespace Stellar.MultiTool;

// Dungeon tool, START COUNTDOWN panel — "Skip start countdown screen". Research + traps: Dungeon-Start-Countdown.md.
//
// The dungeon start lock is CLIENT-ONLY: hero_dungeon_open_window (the Ready-state "N s" countdown) and
// hero_dungeon_begin_ready_tpl ("Ready!" / "Start!") each call Z.UIMgr:SetUIViewInputIgnore(key, all, true) in OnActive
// and clear it in OnDeActive (open_window_view.lua:24/233, begin_ready_tpl_view.lua:21/57). So not opening / closing those
// two views early is all it takes — no attr, no EIgnoreMaskSource.EAttr, no server lock is touched.
//
// 1. Members: the server's NotifyStartPlayingDungeon opens hero_dungeon_open_window in Ready (world_ntf_impl.lua:342-349 →
//    HeroDungeonVM.OpenDungeonOpenView). A Z.UIMgr:OpenView wrapper (own guard __stellarMtStartSkipInstalled, own flag
//    __stellarMtStartSkipOn) drops it while flowInfo.state >= Ready(2), and drops hero_dungeon_begin_ready_tpl always (its
//    ONLY opener is that window's watcher at state >= Playing, hero_dungeon_open_window_view.lua:193-196 →
//    vm.OpenBeginReadyView :85-88).
//    ⚠️ NEVER while state == Active(1): that is the leader's affix screen with the Start button.
//    ⚠️ ORDER: the Experiment plugin's "Suppress Dungeon Result Screen" ALSO wraps Z.UIMgr.OpenView (its own guard
//    __stellarResultSuppressInstalled). Each wrapper captures the OpenView that is installed at that moment and calls
//    through to it, so the chain holds whichever plugin installs first. Never "restore" a captured original here (that
//    would unhook the other plugin's wrapper), and keep the `__stellarMt…` guard names distinct.
// 2. Leader: the window is already open (affix confirm) when Start flips the state to Ready, so the wrapper never sees an
//    OpenView. A ~4 Hz C# poll (below) runs a compiled-once Lua probe that closes it when state == 2 and it IsActive.
//    Not from a wrapped AsyncStartPlayingDungeon (the click handler keeps running setState after it) and not from a second
//    flowInfo watcher (mutating the watcher list mid-dispatch) — Dungeon-Start-Countdown.md. The same probe also catches
//    a member whose notify raced ahead of the state sync (window opened in state 1, then flipped to Ready).
// 3. The probe also returns readyTime + DungeonsTable.ReadyStateTime so the small HUD card (Plugin.DungeonStart.Hud.cs)
//    shows the game's own remaining-time maths.
//
// Flags live on Z.UIMgr (NEVER plain _G writes — strict-global guard); the poll function and its result are rawset into
// _G (the compile-once poll pattern, Lua-Injection-from-CSharp.md "Polling Lua cheaply"). OFF = the wrapper tail-calls
// the original, the probe isn't run, the HUD window is removed. Applied through the shared Lua-ready retry
// (Plugin.Dungeon.cs StartDgRetry).
public sealed partial class Plugin
{
    private const string StartSkipKey = "dungeon_start_skip";

    private bool _startSkip;
    private IDisposable? _dsPoll;
    private int _dsSkip;   // poll ticks to skip: 0 in Active/Ready (≈4 Hz), slower elsewhere (see DsPollTick)

    // Last probe result. _dsState: -1 = not in a dungeon / unknown, else EDungeonState (Null 0, Active 1, Ready 2,
    // Playing 3, End 4, …; enum_e_dungeon_state.proto). _dsReadyTime = flowInfo.readyTime (Unix SECONDS — ReadInt32,
    // dungeon_flow_info.lua field 3), _dsRst = DungeonsTable.ReadyStateTime (seconds). Both kept from the last Ready poll.
    private int  _dsState = -1;
    private long _dsReadyTime;
    private int  _dsRst;

    // Called from InitDungeon (before its retry check, which also covers this option).
    private void InitDungeonStart()
    {
        _startSkip = _cfg.Get<bool>(StartSkipKey, false);
        if (!_startSkip) return;
        SetStartSkipFlag(true);   // harmless no-op pre-login; the shared retry re-applies once Lua is up
        RegisterDsHud();
        StartDsPoll();
    }

    // Plugin unload: wrapper stays installed but passes through; config untouched. The HUD card is removed here
    // (it is not in _windows, see RegisterDsHud).
    private void DisposeDungeonStart()
    {
        StopDsPoll();
        RemoveDsHud();
        SetStartSkipFlag(false);
    }

    // The window's switch (Plugin.DungeonWindow.cs). One save per click.
    private void ApplyStartSkip(bool on)
    {
        if (on == _startSkip) return;
        _startSkip = on;
        _cfg.Set<bool>(StartSkipKey, on);
        _cfg.Save();
        _services.Log.Info($"[Dungeon] skip start countdown {(on ? "on" : "off")}");
        SetStartSkipFlag(on);
        if (on)
        {
            if (_dsHud == null) RegisterDsHud();
            StartDsPoll();
            if (!_services.Lua.Ready) StartDgRetry();
        }
        else
        {
            StopDsPoll();
            DsReset();
            RemoveDsHud();
            if (!DgNeedsApply) StopDgRetry();
        }
    }

    // Guarded install + flag write (cold: on toggle / retry / after a Lua reset only). Verbatim string so the Lua braces
    // stay literal; only the boolean is concatenated. Plain field reads mirror HeroDungeonVM.GetDungeonState
    // (hero_dungeon_main_vm.lua:505) — no pcall closure per OpenView.
    private void SetStartSkipFlag(bool on)
    {
        _services.Lua.DoString(
@"pcall(function()
  local m = Z.UIMgr
  if not m then return end
  if not m.__stellarMtStartSkipInstalled then
    local orig = m.OpenView
    m.__stellarMtStartOrigOpenView = orig
    m.OpenView = function(self, key, ...)
      if self.__stellarMtStartSkipOn and key then
        if key == 'hero_dungeon_begin_ready_tpl' then return end
        if key == 'hero_dungeon_open_window' then
          local cm = Z.ContainerMgr
          local d = cm and cm.DungeonSyncData
          local fi = d and d.flowInfo
          local st = fi and fi.state
          if type(st) == 'number' and st >= 2 then return end
        end
      end
      return orig(self, key, ...)
    end
    m.__stellarMtStartSkipInstalled = true
  end
  m.__stellarMtStartSkipOn = " + (on ? "true" : "false") + @"
end)");
    }

    // ── poll ─────────────────────────────────────────────────────────────────────────────────────────────────────
    // Probe compiled ONCE into a _G function; each tick sends only the one-line call (Plugin-Performance-Rules.md §4).
    // Result = ONE number (one stack read per poll): readyTime * 1000 + ReadyStateTime * 10 + code, code = state 0..8 or
    // 9 = not in a dungeon / probe error. readyTime is Unix seconds (~1.8e9) → ~1.8e12, exact in a double. readyTime and
    // ReadyStateTime are only filled in Ready (else 0). ReadyStateTime is cached per dungeon id on Z.UIMgr so the table
    // row is fetched once per dungeon (GetRow(id, true) = notErrorWhenNotFound). The close runs only when the toggle's
    // flag is on. Bump the name suffix whenever the body changes so an older build's function can't answer.
    private const string DsPollFn = "__stellarMtDSPollFn1";
    private const string DsPollKey = "__stellarMtDSPack";
    private const string DsPollCall =
        "rawset(_G, '" + DsPollKey + "', nil) local f = rawget(_G, '" + DsPollFn + "') if f then f() end";
    private const string DsPollDefine =
@"do
  local function probe()
    local sm = Z.StageMgr
    if not (sm and sm.GetIsInDungeon()) then return 9, 0, 0 end
    local fi = Z.ContainerMgr.DungeonSyncData.flowInfo
    local st = (fi and fi.state) or 0
    if st ~= 2 then return st, 0, 0 end
    local m = Z.UIMgr
    local id = sm.GetCurrentDungeonId()
    if m.__stellarMtDSRstId ~= id then
      local row = Z.TableMgr.GetTable('DungeonsTableMgr').GetRow(id, true)
      m.__stellarMtDSRstCache = (row and row.ReadyStateTime) or 0
      m.__stellarMtDSRstId = id
    end
    if m.__stellarMtStartSkipOn and m:IsActive('hero_dungeon_open_window') then
      m:CloseView('hero_dungeon_open_window')
    end
    return 2, fi.readyTime or 0, m.__stellarMtDSRstCache or 0
  end
  rawset(_G, '" + DsPollFn + @"', function()
    local ok, st, rt, rst = pcall(probe)
    if not ok or type(st) ~= 'number' or st < 0 or st > 8 then st, rt, rst = 9, 0, 0 end
    if type(rt) ~= 'number' or rt < 0 then rt = 0 end
    if type(rst) ~= 'number' or rst < 0 then rst = 0 elseif rst > 99 then rst = 99 end
    rawset(_G, '" + DsPollKey + @"', rt * 1000 + rst * 10 + st)
  end)
end";

    private void StartDsPoll()
    {
        if (_dsPoll != null) return;
        _dsSkip = 0;
        // 250 ms ≈ 267 ms at the 30 Hz plugin tick (IFramework.Every rounds up). Every tick first checks the cheap C#
        // gates; the Lua probe only runs in world, and slows down outside Active/Ready (DsPollTick).
        _dsPoll = _services.Framework.Every(TimeSpan.FromMilliseconds(250), DsPollTick);
    }

    private void StopDsPoll()
    {
        _dsPoll?.Dispose();
        _dsPoll = null;
    }

    private void DsPollTick()
    {
        if (!_startSkip) { StopDsPoll(); return; }
        var cs = _services.ClientState;
        if (cs.Phase != GamePhase.World || !cs.IsWorldActive || (cs.UiState & GameUIState.Loading) != 0
            || !_services.Lua.Ready)
        {
            DsReset();
            _dsSkip = 0;   // probe right away once the world is back
            return;
        }
        if (_dsSkip > 0) { _dsSkip--; return; }

        if (!DsPoll(out double packed)) { DsReset(); _dsSkip = 7; return; }
        long v = (long)packed;
        int code = (int)(v % 10);
        int prev = _dsState;
        _dsState = code == 9 ? -1 : code;
        if (_dsState == 2)
        {
            _dsReadyTime = v / 1000;
            _dsRst = (int)(v / 10 % 100);
        }
        else if (prev == 2 && _dsState >= 3) DsFireStart();   // Playing reached before our own count hit 0

        // Active / Ready: ~4 Hz (catch the leader's Start quickly; the HUD needs the Playing flip). In a dungeon in any
        // other state: ~1 Hz. Not in a dungeon: ~0.5 Hz (Active always precedes Ready, so nothing is missed).
        _dsSkip = _dsState == 1 || _dsState == 2 ? 0 : _dsState < 0 ? 7 : 3;
    }

    // One-line call + one number read. A missing result = the function is gone (first tick, or a fresh Lua state after
    // a relog) → define it, re-apply the wrapper (same fresh state lost it), call again.
    private bool DsPoll(out double packed)
    {
        _services.Lua.DoString(DsPollCall);
        if (_services.Lua.TryReadGlobalNumber(DsPollKey, out packed)) return true;
        _services.Lua.DoString(DsPollDefine);
        SetStartSkipFlag(_startSkip);
        _services.Lua.DoString(DsPollCall);
        return _services.Lua.TryReadGlobalNumber(DsPollKey, out packed);
    }

    private void DsReset()
    {
        _dsState = -1;
    }
}
