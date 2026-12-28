using System;

namespace Stellar.MultiTool;

// Dungeon tool, RESULT SCREEN panel — the two "leave faster" options that act THROUGH the result window (so both do
// nothing while the Experiment plugin's "Suppress Dungeon Result Screen" is on: the window never opens, so the wrapped
// VM functions below are never called).
//
// Coexistence (Plugin.Dungeon.cs): every field here is `__stellarMt…`; Experiment's result-suppress wraps OTHER functions
// (Z.UIMgr.OpenView, vm.OpenHeroView) with its own `__stellar…` guards, and each wrapper calls through to whatever was
// installed before it, so the two plugins' wrappers stack in either install order.
//
// Both are pure-Lua wrappers on the game's cached settlement VM (Z.VMMgr.GetVM('hero_dungeon_settled_window') — the
// SAME singleton the view binds as self.vm in its ctor, hero_dungeon_settled_window_view.lua:20), installed ONCE
// (guard fields on the VM table), never unwrapped, and gated by flags on Z.UIMgr (NEVER _G — strict-global guard,
// Lua-Injection-from-CSharp.md). Flag OFF = tail-call the captured original. No native Lua->C# callback anywhere.
//
// 1. Instant Leave. The view hides the Leave button in OnActive (view.lua:71) and shows it from btnShow (view.lua:370)
//    on the 1 s DungeonSettle timer tick once vm.GetContinueButtonDelaySeconds(dungeonId) <= time. The view calls it
//    as a FIELD lookup each tick ((self.vm).GetContinueButtonDelaySeconds), so replacing the field on the VM table
//    is enough: ON -> 0. GetPraiseViewDelaySeconds (the praise auto-open) is deliberately untouched.
//    btnShow only runs on HeroDungeonSettleTime events, and the timer's first one is at time=1 (~1 s). So the
//    BeginDungeonSettle wrapper (below) also, when Instant is ON, waits ONE frame (OnActive must finish first: it
//    sets dungeonId_/isTeamExceed_ and registers btnShow AFTER calling BeginDungeonSettle, view.lua:69-94) and
//    dispatches HeroDungeonSettleTime(0) once -> btnShow shows the button at open. btnShow is the event's ONLY
//    listener (sole Add = view.lua:94, sole Dispatch = the vm timer), and the timer is untouched, so nothing else
//    sees the extra event. Skipped unless the praise delay is a number > 0, so time=0 can never hit btnShow's
//    `showPraiseViewTime <= time -> closeView` (rows with SettlementTime [] return nil -> btnShow would error).
// 1b. Instant Leave keeps the button "Leave" (user decision 2026-12-15). In party runs btnShow relabels it "Pass" once
//    the server flow reaches DungeonStateVote (~5-10 s in): isTeamExceed_ and state == Vote and vm.CheckHasVote(id)
//    -> label Pass + isHaveVote_ = true, and the click then opens the praise view instead of leaving (view.lua:388-393,
//    click view.lua:79-88). We can NOT simply force vm.CheckHasVote false — its other callers drive the victory pose:
//    vm.lua:94 (OpenHeroView/playTimeLine: false = the victory Timeline is never played), view.lua:635
//    (creatPlayerInfo: false = no model placement / victory action), praise_vm.lua:17 (the praise auto-open at the
//    praise delay — left untouched). So the override is SCOPED: the BeginDungeonSettle wrapper (inside OnActive, before
//    it registers self.btnShow at view.lua:94) puts an instance-level wrapper on the view's btnShow that, while Instant
//    is ON, clears isHaveVote_ and sets Z.UIMgr.__stellarMtNoVoteScope for the synchronous duration of the original call;
//    the vm.CheckHasVote wrapper returns false ONLY inside that scope. Result: label stays "Leave", the click quits
//    (StopTimer -> ClearTimeLine -> QuitDungeon), closeView at the praise delay just ClearTimeLine()s.
// 2. Auto leave. Wrap vm.BeginDungeonSettle — called ONLY from the view's OnActive (view.lua:69), i.e. exactly once
//    per result-window open. ON -> after the original runs, start a coroutine (Z.CoroUtil.create_coro_xpcall, the
//    same runner AddAsyncClick uses, ui_base.lua:470) that waits Z.Delay(delay) (define.lua:706, async wait, needs a
//    coroutine + cancel token) on a token from Z.CancelSource.Rent() (reddot_mgr.lua:24 pattern; the view's own
//    cancelSource is not reachable from the VM), then replays the Leave button's non-vote branch (view.lua:78-88):
//    StopTimer(DungeonSettle) -> ClearTimeLine -> vm.QuitDungeon(token). Even in party "Pass" runs (user-approved:
//    auto leave quits and skips praise). Guards: a per-open generation counter (a re-open supersedes the pending
//    leave, never double-fires), still-ON re-check after the wait, and Z.UIMgr:IsActive('hero_dungeon_settled_window')
//    (user already left / window closed -> abort). Delay 0 still waits 0.1 s so the quit never runs synchronously
//    inside OnActive (BeginDungeonSettle is called before the view's click handlers / init exist).
//    If QuitDungeon errors (e.g. server refuses LeaveScene), the click order above has already stopped the settle
//    timer, which is the ONLY thing that shows the Leave button — so the error handler un-hides the button itself
//    (same calls as btnShow, view.lua:385-399) so the player is never stranded without a way out.
//    The rented CancelSource is recycled exactly once (success or error; Lua-Injection doc: leak otherwise).
public sealed partial class Plugin
{
    private const string LeaveInstantKey = "dungeon_instant_leave";
    private const string LeaveAutoKey    = "dungeon_auto_leave";
    private const string LeaveDelayKey   = "dungeon_auto_leave_delay";

    private bool _instantLeave;
    private bool _autoLeave;           // the SAVED switch; AutoLeaveOn is what actually runs
    private int  _autoLeaveDelaySec;   // 0..10 s, whole seconds

    // Auto leave is a sub-switch of Show Leave (approved prototype multitool-dungeon-autoleave-lock.html): it only takes
    // effect while Show Leave is ON. The saved _autoLeave is KEPT when Show Leave goes off, so turning Show Leave back on
    // restores it as it was (same as the cutscene HUD sub-switch). THIS is what SetLeaveFlags pushes to the Lua hooks
    // (hero + Tag), so auto leave can never fire while Show Leave is off.
    private bool AutoLeaveOn => _instantLeave && _autoLeave;

    private bool LeaveOptionsOn => _instantLeave || AutoLeaveOn;   // == _instantLeave; spelled out for the reader

    // Called from InitDungeon (before its retry check, which also covers these options).
    private void InitDungeonLeave()
    {
        _instantLeave      = _cfg.Get<bool>(LeaveInstantKey, false);
        _autoLeave         = _cfg.Get<bool>(LeaveAutoKey, false);
        _autoLeaveDelaySec = Math.Clamp(_cfg.Get<int>(LeaveDelayKey, 3), 0, 10);
        // Harmless no-op pre-login (no Z.UIMgr); the shared retry in Plugin.Dungeon.cs re-applies once Lua is up.
        if (LeaveOptionsOn) SetLeaveFlags();
    }

    // Plugin unload: switch both off at the Z.UIMgr instance (wrappers stay installed and pass straight through),
    // without touching the persisted config. The retry is stopped by DisposeDungeon.
    private void DisposeDungeonLeave() => SetLeaveFlagsRaw(false, false, _autoLeaveDelaySec);

    // The window's switches (Plugin.DungeonWindow.cs). One save per click (MultiTool-Plugin.md §4.1).
    private void ApplyInstantLeave(bool on)
    {
        if (on == _instantLeave) return;
        _instantLeave = on;
        _cfg.Set<bool>(LeaveInstantKey, on);
        _cfg.Save();
        _services.Log.Info($"[Dungeon] show Leave immediately {(on ? "on" : "off")} (auto leave effective {(AutoLeaveOn ? "on" : "off")})");
        AfterLeaveOptionChanged();   // re-pushes BOTH flags: the effective auto leave follows Show Leave
    }

    private void ApplyAutoLeave(bool on)
    {
        if (on == _autoLeave) return;
        _autoLeave = on;
        _cfg.Set<bool>(LeaveAutoKey, on);
        _cfg.Save();
        _services.Log.Info($"[Dungeon] auto leave {(on ? "on" : "off")} (effective {(AutoLeaveOn ? "on" : "off")}, delay {_autoLeaveDelaySec} s)");
        AfterLeaveOptionChanged();
    }

    private void ApplyAutoLeaveDelay(float v)
    {
        // Whole-second steps. The slider fires Set continuously while dragging; only act on an actual step change so
        // a drag doesn't recompile the Lua chunk every frame. The config is saved once after the drag settles.
        int sec = Math.Clamp((int)MathF.Round(v), 0, 10);
        if (sec == _autoLeaveDelaySec) return;
        _autoLeaveDelaySec = sec;
        _cfg.Set<int>(LeaveDelayKey, sec);
        ScheduleDgDelaySave();
        if (AutoLeaveOn) SetLeaveFlags();   // the delay only matters while auto leave is effective; re-sent when it becomes so
    }

    private void AfterLeaveOptionChanged()
    {
        SetLeaveFlags();
        if (DgNeedsApply && !_services.Lua.Ready) StartDgRetry();
    }

    private void SetLeaveFlags() => SetLeaveFlagsRaw(_instantLeave, AutoLeaveOn, _autoLeaveDelaySec);

    // The guarded install + flag write. Verbatim string so Lua braces stay literal; only the two booleans and the int
    // are concatenated. Installs only when an option is ON (so a user who never enables them never gets the wrappers);
    // flag writes alone are harmless either way. Statements never start with '(' (Lua call-continuation gotcha).
    private void SetLeaveFlagsRaw(bool instant, bool auto, int delaySec)
    {
        _services.Lua.DoString(
@"pcall(function()
  local m = Z.UIMgr
  if not m then return end
  m.__stellarMtInstantLeaveOn = " + (instant ? "true" : "false") + @"
  m.__stellarMtAutoLeaveOn = " + (auto ? "true" : "false") + @"
  m.__stellarMtAutoLeaveDelay = " + delaySec.ToString(System.Globalization.CultureInfo.InvariantCulture) + @"
  if not (m.__stellarMtInstantLeaveOn or m.__stellarMtAutoLeaveOn) or not Z.VMMgr then return end
  local vm = (Z.VMMgr.GetVM)('hero_dungeon_settled_window')
  if not vm then return end
  if not vm.__stellarMtInstantLeaveInstalled then
    local origDelay = vm.GetContinueButtonDelaySeconds
    vm.__stellarMtOrigGetContinueButtonDelaySeconds = origDelay
    vm.GetContinueButtonDelaySeconds = function(...)
      if m.__stellarMtInstantLeaveOn then return 0 end
      return origDelay(...)
    end
    vm.__stellarMtInstantLeaveInstalled = true
  end
  if not vm.__stellarMtNoVoteInstalled then
    local origVote = vm.CheckHasVote
    vm.__stellarMtOrigCheckHasVote = origVote
    vm.CheckHasVote = function(...)
      if m.__stellarMtNoVoteScope then return false, nil end   -- only ever set inside our btnShow wrapper
      return origVote(...)
    end
    vm.__stellarMtNoVoteInstalled = true
  end
  if not vm.__stellarMtBeginSettleInstalled then
    local origBegin = vm.BeginDungeonSettle
    vm.__stellarMtOrigBeginDungeonSettle = origBegin
    m.__stellarMtAutoLeaveGen = 0
    vm.BeginDungeonSettle = function(...)
      local r = origBegin(...)
      -- Scoped no-vote btnShow (see the header, 1b). Runs inside OnActive BEFORE it registers self.btnShow (view.lua:94).
      pcall(function()
        local v = m:GetView('hero_dungeon_settled_window')
        if not v or type(v.btnShow) ~= 'function' or v.btnShow == m.__stellarMtBtnShowWrap then return end
        local origShow = v.btnShow
        local function wrap(self, ...)
          if not m.__stellarMtInstantLeaveOn then return origShow(self, ...) end
          self.isHaveVote_ = false   -- never set back by the game (only view.lua:392 writes it)
          m.__stellarMtNoVoteScope = true
          local ok, err = pcall(origShow, self, ...)
          m.__stellarMtNoVoteScope = false
          if not ok then error(err, 0) end
        end
        v.btnShow = wrap
        m.__stellarMtBtnShowWrap = wrap
      end)
      if m.__stellarMtInstantLeaveOn then
        local p = vm.GetPraiseViewDelaySeconds(Z.StageMgr.GetCurrentDungeonId())
        if type(p) == 'number' and p > 0 then
          local ics = Z.CancelSource.Rent()
          local irec = false
          local function irecycle()
            if not irec then irec = true; ics:Recycle() end
          end
          Z.CoroUtil.create_coro_xpcall(function()
            -- One frame (Z.Yield = ZTaskUtils.YieldForLua, define.lua:702); Z.Delay fallback if it is ever absent.
            if Z.Yield then Z.Yield(ics:CreateToken()) else Z.Delay(0.05, ics:CreateToken()) end
            irecycle()
            if m.__stellarMtInstantLeaveOn and m:IsActive('hero_dungeon_settled_window') then
              Z.EventMgr:Dispatch(Z.ConstValue.HeroDungeonSettleTime, 0)
            end
          end, function(err)
            irecycle()
            if err ~= Z.CancelException and logError then
              logError('[Stellar MultiTool] instant leave failed: ' .. tostring(err))
            end
          end)()
        end
      end
      if m.__stellarMtAutoLeaveOn then
        m.__stellarMtAutoLeaveGen = (m.__stellarMtAutoLeaveGen or 0) + 1
        local gen = m.__stellarMtAutoLeaveGen
        local delay = tonumber(m.__stellarMtAutoLeaveDelay) or 0
        if delay < 0.1 then delay = 0.1 end
        local cs = Z.CancelSource.Rent()
        local recycled = false
        local function recycle()
          if not recycled then recycled = true; cs:Recycle() end
        end
        local function live()
          return gen == m.__stellarMtAutoLeaveGen and m.__stellarMtAutoLeaveOn
            and m:IsActive('hero_dungeon_settled_window')
        end
        local runner = Z.CoroUtil.create_coro_xpcall(function()
          Z.Delay(delay, cs:CreateToken())
          if not live() then recycle(); return end
          m.__stellarMtAutoLeaveGen = gen + 1   -- consume: this open can never fire twice
          Z.GlobalTimerMgr:StopTimer(E.GlobalTimerTag.DungeonSettle)
          Z.UITimelineDisplay:ClearTimeLine()
          vm.QuitDungeon(cs:CreateToken())
          recycle()
        end, function(err)
          recycle()
          if err == Z.CancelException then return end
          if logError then logError('[Stellar MultiTool] auto leave failed: ' .. tostring(err)) end
          -- The settle timer (sole driver of the Leave button) may already be stopped: un-hide the button so the
          -- player can still leave by hand (same calls btnShow makes).
          pcall(function()
            local v = m:GetView('hero_dungeon_settled_window')
            if v and v.IsActive and v.continueBtn_ then
              if v.cont_lab_bottom_ then v.cont_lab_bottom_.Ref.UIComp:SetVisible(false) end
              v.continueBtn_.Ref.UIComp:SetVisible(true)
            end
          end)
        end)
        runner()
      end
      return r
    end
    vm.__stellarMtBeginSettleInstalled = true
  end
end)");
        // Tag / HideSeek has its own result views and never reaches BeginDungeonSettle (Plugin.DungeonLeave.Tag.cs).
        // Same install-only-when-ON rule; it reads the flags written just above.
        if (instant || auto) InstallTagLeaveHook();
    }
}
