namespace Stellar.MultiTool;

// Dungeon tool, RESULT SCREEN panel — the same two "leave faster" switches (Plugin.DungeonLeave.cs), extended to the
// Starland Tag / HideSeek mode (Dungeon-Settlement-Modes.md, Tag row). Tag never reaches the hero window's
// BeginDungeonSettle, so the hero wrappers do nothing there; this file adds ONE more wrapper for Tag only.
// Paths below are under Resources\release_4.7\lua\lua\.
//
// Game flow: dungeon_vm.lua handleNewSettlementFlow (:284-286, only while flowInfo.state == Settlement, i.e. it can
// re-run on every DungeonSyncData update while settling) calls GetVM('hideseek').HandleAndCacheSettlementData()
// (hideseek_vm.lua:238, a FIELD call on the require-cached VM table, vm_mgr.lua:31 — so replacing the field works and
// survives VMMgr.UnInit) and THEN Z.UIMgr:OpenView('hideseek_settlement_team'). The team view shows its Next button at
// 3 s and auto-jumps at 10 s (hideseek_settlement_team_view.lua:11-12, startTimers :61); the personal view's btn_leave
// (hideseek_settlement_personal_view.lua:127) runs onLeaveClick (:189) = world_proxy.LeaveScene(view token) +
// CloseView — clickable at once, but nothing ever auto-leaves (the server kicks at ~60 s).
//
// The wrapper calls the original FIRST, then (only while a switch is ON, flags on Z.UIMgr set by SetLeaveFlagsRaw):
// 1. Instant Leave -> wait for the team view to be ACTIVE AND LOADED (OpenView is async: UIBase.Load -> LoadFinish ->
//    OnActive/OnShow/OnRefresh, ui_base.lua:132-171; IsActive alone flips true before the prefab exists, :57), then
//    call the view's own onNextStepClick (team_view.lua:190 = stopTimers + autoClose: close team, open personal —
//    exactly the Next button / the 10 s auto-jump). Polled in a Lua coroutine every 0.1 s for at most ~5 s; it stops
//    early if the switch goes off, the scene changes or the personal view is already up. No C#-side polling.
// 2. Auto leave -> after dungeon_auto_leave_delay s (same semantics as the hero auto leave: 0 still waits 0.1 s so the
//    quit never runs synchronously inside the settlement handler), leave the way a real click does: if the personal
//    view is up, call its onLeaveClick (personal_view.lua:189 — LeaveScene with the VIEW's cancel token + close);
//    if the team view is still up (Instant OFF and delay < 10 s), make the same LeaveScene call with our own token
//    and close the team view. An error (e.g. the server refuses LeaveScene) leaves the views as they are, so the
//    player still has the game's own buttons — nothing to un-hide, unlike the hero window.
//
// Once-per-result latch: keyed on DungeonSyncData.sceneUuid (stru_dungeon_sync_data.proto:38; read the same way in
// dialog_viewdata_manager.lua:67). A Tag match is one dungeon scene, so re-runs of the handler during the same
// settlement are ignored and the next match (new scene) fires again. If sceneUuid is missing/0 the fallback is "only
// fire when neither Tag result view is already up". The pending auto leave is cancelled (checked after the wait, like
// the hero version) by: a per-result generation counter, the switch going OFF, a scene change, or both Tag result
// views being closed (the player clicked Leave themselves). Both switches OFF -> pure tail-call, game untouched.
// Rented CancelSources are recycled exactly once on every path (Lua-Injection-from-CSharp.md).
public sealed partial class Plugin
{
    // Install-once (guard field on the hideseek VM). Called from SetLeaveFlagsRaw only while a leave option is ON, so
    // it rides the same pre-login retry. Constant chunk; statements never start with '(' (call-continuation gotcha).
    private void InstallTagLeaveHook() => _services.Lua.DoString(TagLeaveLua);

    private const string TagLeaveLua =
@"pcall(function()
  local m = Z.UIMgr
  if not m or not Z.VMMgr then return end
  local hs = (Z.VMMgr.GetVM)('hideseek')
  if not hs or hs.__stellarMtTagSettleInstalled then return end
  local orig = hs.HandleAndCacheSettlementData
  if type(orig) ~= 'function' then return end
  hs.__stellarMtOrigHandleAndCacheSettlementData = orig
  m.__stellarMtTagLeaveGen = 0
  local TEAM, PERS = 'hideseek_settlement_team', 'hideseek_settlement_personal'
  local function sceneKey()
    local d = Z.ContainerMgr and Z.ContainerMgr.DungeonSyncData
    local u = d and d.sceneUuid
    if u == nil or u == 0 then return nil end
    return tostring(u)
  end
  local function loaded(key)
    local v = m:GetView(key)
    if v and v.IsActive and v.IsLoaded then return v end
    return nil
  end
  local function onScreen() return m:IsActive(TEAM) or m:IsActive(PERS) end
  local function rent()
    local cs = Z.CancelSource.Rent()
    local done = false
    return cs, function() if not done then done = true; cs:Recycle() end end
  end
  local function skipTeam(key)
    local cs, recycle = rent()
    Z.CoroUtil.create_coro_xpcall(function()
      local v
      for _ = 1, 50 do
        Z.Delay(0.1, cs:CreateToken())
        if not m.__stellarMtInstantLeaveOn or sceneKey() ~= key or m:IsActive(PERS) then break end
        v = loaded(TEAM)
        if v then break end
      end
      recycle()
      if v and m.__stellarMtInstantLeaveOn and v.IsActive and type(v.onNextStepClick) == 'function' then
        v:onNextStepClick()
      end
    end, function(err)
      recycle()
      if err ~= Z.CancelException and logError then
        logError('[Stellar MultiTool] tag instant leave failed: ' .. tostring(err))
      end
    end)()
  end
  local function autoLeave(key)
    m.__stellarMtTagLeaveGen = (m.__stellarMtTagLeaveGen or 0) + 1
    local gen = m.__stellarMtTagLeaveGen
    local delay = tonumber(m.__stellarMtAutoLeaveDelay) or 0
    if delay < 0.1 then delay = 0.1 end
    local cs, recycle = rent()
    Z.CoroUtil.create_coro_xpcall(function()
      Z.Delay(delay, cs:CreateToken())
      if not (gen == m.__stellarMtTagLeaveGen and m.__stellarMtAutoLeaveOn and sceneKey() == key and onScreen()) then
        recycle(); return
      end
      m.__stellarMtTagLeaveGen = gen + 1   -- consume: this result can never fire twice
      local pv = loaded(PERS)
      if pv and type(pv.onLeaveClick) == 'function' then
        recycle()
        pv:onLeaveClick()
      else
        local proxy = require('zproxy.world_proxy')
        proxy.LeaveScene(cs:CreateToken())
        recycle()
        if m:IsActive(TEAM) then m:CloseView(TEAM) end
      end
    end, function(err)
      recycle()
      if err ~= Z.CancelException and logError then
        logError('[Stellar MultiTool] tag auto leave failed: ' .. tostring(err))
      end
    end)()
  end
  hs.HandleAndCacheSettlementData = function(...)
    local r = orig(...)
    pcall(function()
      if not (m.__stellarMtInstantLeaveOn or m.__stellarMtAutoLeaveOn) then return end
      local key = sceneKey()
      if key then
        if key == m.__stellarMtTagLatchKey then return end
        m.__stellarMtTagLatchKey = key
      elseif onScreen() then
        return
      end
      if m.__stellarMtInstantLeaveOn then skipTeam(key) end
      if m.__stellarMtAutoLeaveOn then autoLeave(key) end
    end)
    return r
  end
  hs.__stellarMtTagSettleInstalled = true
end)";
}
