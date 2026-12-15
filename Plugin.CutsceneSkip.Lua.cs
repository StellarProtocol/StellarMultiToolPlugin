using System.Globalization;

namespace Stellar.MultiTool;

// Skip cutscenes — the Lua side (secondary path + isInFlow/canSkip info for the Harmony path). See Plugin.CutsceneSkip.cs.
public sealed partial class Plugin
{
    // Releases a C# claim only if it is still ours (a Lua claim is -id, a newer C# claim is another id).
    private void ReleaseCutClaim(int id)
    {
        if (!_services.Lua.Ready) return;
        _services.Lua.DoString("if rawget(_G,'__stellarMtCutClaim')==" + id.ToString(CultureInfo.InvariantCulture) +
                               " then rawset(_G,'__stellarMtCutClaim',nil) end");
    }

    // Compiled ONCE per Lua state into _G.__stellarMtCutInstall(on, harmony) → true when the wrapper is on the CURRENT
    // cutscene VM table. CutCallChunk calls it and parks the result in _G.__stellarMtCutOk (read back by C#).
    //
    // Install guard = vm.__stellarMtCutSkipInstalled on the VM table itself (NOT a C# bool — that was the old bug): a
    // re-initialised VM table simply has no guard and gets wrapped again. Flags (on, harmony) live on the VM table too.
    // Globals are only touched with rawget/rawset (_G has a strict __newindex guard, Lua-Injection-from-CSharp.md).
    //
    // OnPlayCutscene wrapper (runs on ON_PLAY_CUTSCENE, after the original):
    //  - parks "id inFlow skipType canSkip" in _G.__stellarMtCutPlay for the Harmony path (only Lua knows isInFlow);
    //  - arms a 0.1 s game Lua timer (Z.GlobalTimerMgr — pure Lua closure, no Lua→C# callback). Each tick: if C# has
    //    claimed the id (__stellarMtCutClaim == id) → stand down. With the Harmony patch applied it waits GRACE ticks
    //    (~0.5 s) for that claim; otherwise (or if C# never claims) it claims -id and runs the native skip itself:
    //    in a flow, CloseOptionView + SkipAllFlow ONCE, then Z.LuaBridge.SkipCutScene() on later ticks; up to MAXTRIES.
    // OnStopCutscene wrapper: stops the timer for that id and logs the end when Lua owned it.
    private const string CutsceneDefineChunk =
@"rawset(_G, '__stellarMtCutInstall', function(on, harmony)
  if not Z or not Z.VMMgr or not Z.GlobalTimerMgr then return false end
  local vm = (Z.VMMgr.GetVM)('cutscene')
  if not vm or not vm.OnPlayCutscene or not vm.OnStopCutscene then return false end
  if not vm.__stellarMtCutSkipInstalled then
    local origPlay, origStop = vm.OnPlayCutscene, vm.OnStopCutscene
    -- Never skipped (same ids as CutsceneBlockPatch.Classify): generic black fades used by scene transitions + result victory pose
    local keep = { [1001] = true, [1002] = true, [1003] = true, [50100601] = true, [50100602] = true }
    local TKEY, MAXTRIES, GRACE = 'stellar_mt_cutscene_skip', 15, 5
    local function log(s)
      local q = rawget(_G, '__stellarMtCutLog') or ''
      if #q < 8000 then rawset(_G, '__stellarMtCutLog', q .. s .. '\n') end
    end
    vm.OnPlayCutscene = function(cutsceneId, isInFlow, skipType, ...)
      origPlay(cutsceneId, isInFlow, skipType, ...)
      if not vm.__stellarMtCutSkipOn or keep[cutsceneId] then return end
      pcall(function()
        local canSkip = '?'
        local ok, row = pcall(function() return (Z.TableMgr.GetTable('CutsceneTableMgr').GetRow)(cutsceneId) end)
        if ok and row then canSkip = tostring(row.CanSkip) end
        local desc = 'id=' .. tostring(cutsceneId) .. ' inFlow=' .. tostring(isInFlow) .. ' skipType=' ..
                     tostring(skipType) .. ' canSkip(table)=' .. canSkip
        rawset(_G, '__stellarMtCutPlay', tostring(cutsceneId) .. ' ' .. (isInFlow and '1' or '0') .. ' ' ..
                                       tostring(skipType) .. ' ' .. canSkip)
        local harmony = vm.__stellarMtCutHarmony
        vm.__stellarMtCutPendingId = cutsceneId
        vm.__stellarMtCutTries = 0
        local n, owned, flowSent = 0, false, false
        local function stop()
          vm.__stellarMtCutPendingId = nil
          Z.GlobalTimerMgr:StopTimer(TKEY)
        end
        Z.GlobalTimerMgr:StartTimer(TKEY, function()
          if vm.__stellarMtCutPendingId ~= cutsceneId or not vm.__stellarMtCutSkipOn then
            if owned and rawget(_G, '__stellarMtCutClaim') == -cutsceneId then rawset(_G, '__stellarMtCutClaim', nil) end
            stop()
            return
          end
          n = n + 1
          if not owned then
            if rawget(_G, '__stellarMtCutClaim') == cutsceneId then stop() return end   -- the Harmony path owns it
            if harmony and n < GRACE then return end                                    -- give C# time to claim
            owned = true
            rawset(_G, '__stellarMtCutClaim', -cutsceneId)
            log('play ' .. desc .. ' path=lua action=' .. (isInFlow and 'flow' or 'skip') ..
                (harmony and ' (harmony path did not claim it)' or ''))
          end
          local tries = vm.__stellarMtCutTries + 1
          vm.__stellarMtCutTries = tries
          if tries > MAXTRIES then
            log('id=' .. tostring(cutsceneId) .. ' giving up after ' .. MAXTRIES .. ' skip call(s) (path=lua)')
            if rawget(_G, '__stellarMtCutClaim') == -cutsceneId then rawset(_G, '__stellarMtCutClaim', nil) end
            stop()
            return
          end
          pcall(function()
            if isInFlow and not flowSent then
              flowSent = true
              local tvm = (Z.VMMgr.GetVM)('talk_option')
              if tvm and tvm.CloseOptionView then (tvm.CloseOptionView)() end
              (Z.EPFlowBridge.SkipAllFlow)()
            else
              (Z.LuaBridge.SkipCutScene)()
            end
          end)
        end, 0.1, MAXTRIES + GRACE + 2, true)
      end)
    end
    vm.OnStopCutscene = function(cutsceneId, ...)
      if vm.__stellarMtCutPendingId ~= nil and vm.__stellarMtCutPendingId == cutsceneId then
        pcall(function()
          if rawget(_G, '__stellarMtCutClaim') == -cutsceneId then
            log('id=' .. tostring(cutsceneId) .. ' ended after ' .. tostring(vm.__stellarMtCutTries) .. ' skip call(s) (path=lua)')
            rawset(_G, '__stellarMtCutClaim', nil)
          end
          Z.GlobalTimerMgr:StopTimer(TKEY)
        end)
        vm.__stellarMtCutPendingId = nil
      end
      return origStop(cutsceneId, ...)
    end
    vm.__stellarMtCutSkipInstalled = true
  end
  vm.__stellarMtCutSkipOn = on and true or false
  vm.__stellarMtCutHarmony = harmony and true or false
  return true
end)";
}
