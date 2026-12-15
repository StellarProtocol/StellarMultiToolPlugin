using System;
using System.Diagnostics;
using System.Globalization;

namespace Stellar.MultiTool;

// Skip cutscenes v4 — the BLOCK path (CutsceneBlockPatch.cs decides; research Knowledge Base\Cutscene-Skip.md
// "Native end path"). Plain world cutscenes never start: the Play prefix calls OnCutsceneBlocked (inside Play, O(1):
// record + one Post) and returns false. On the NEXT plugin tick (never inside Play: ON_PLAY_CUTSCENE is sent by the
// caller AFTER Play returns) the drain, per blocked id:
//  1. claims it in _G.__stellarMtCutClaim so the Lua wrapper's fallback timer stands down (it waits ~0.5 s for a claim);
//  2. raises the manager's private OnCutscenePlay(id) event (WaitFadeManager black-mask-out + StreamingManager mode —
//     without it a stuck black screen);
//  3. if the Lua play info now says isInFlow=1 (an EPFlow cutscene the EPFlow marker missed) → REPLAYS it for real
//     (prefix bypass) so the v3 Skip path ends it the flow-safe way, instead of leaving the flow node hanging;
//  4. else CutsceneManager.Complete(id) (= Stop(id,true,false)+Unload+OnComplete, works when not running) → every end
//     callback fires: CutScenePlayEnd notify, ON_STOP/ON_FINISH, level_event 9, the caller's closures.
// The claim is released ~1 s later by the 1 Hz CutsceneTick (by then ON_STOP has stopped the Lua timer).
// UI-pass ids go through the same queue as CLAIM-ONLY entries: C# never ends them, so without a claim the Lua fallback
// timer would skip them after its grace period.
// Lost either way (accepted in the design): timeline-embedded signals, TLog "ScenarioEnd" telemetry, desc.OnPlay.
public sealed partial class Plugin
{
    private const int CutQueueMax = 8;
    private readonly int[] _cutQId = new int[CutQueueMax];
    private readonly float[] _cutQStart = new float[CutQueueMax];
    private readonly long[] _cutQTs = new long[CutQueueMax];
    private readonly object?[] _cutQMgr = new object?[CutQueueMax];   // null = claim-only (UI pass)
    private int _cutQCount;
    private bool _cutQPosted;
    private Action? _cutQDrainFn;                                      // cached → Post never allocates a delegate
    private int _cutBlkClaimId;
    private float _cutBlkClaimSec;

    // Called INSIDE CutsceneManager.Play by the prefix (game thread). false = queue full → the prefix lets Play run and
    // the cutscene takes the Skip path instead (never block what we could not complete).
    private bool OnCutsceneBlocked(object mgr, int id, float start)
    {
        if (!CutEnqueue(mgr, id, start)) return false;
        _services.Log.Info($"[Cutscene] play id={id} start={start:0.##} path=block reason=world " +
                           $"canSkip(table)={CutsceneBlockPatch.CanSkipText(id)}");
        return true;
    }

    private bool CutEnqueue(object? mgr, int id, float start)
    {
        if (_cutQCount >= CutQueueMax) return false;
        int i = _cutQCount++;
        _cutQId[i] = id;
        _cutQStart[i] = start;
        _cutQTs[i] = Stopwatch.GetTimestamp();
        _cutQMgr[i] = mgr;
        if (!_cutQPosted)
        {
            _cutQPosted = true;
            _cutQDrainFn ??= new Action(CutQueueDrain);
            _services.Framework.Post(_cutQDrainFn);
        }
        return true;
    }

    // Next plugin tick. Runs even if the toggle went OFF meanwhile — a blocked cutscene MUST still be completed.
    private void CutQueueDrain()
    {
        _cutQPosted = false;
        int n = _cutQCount;
        for (int i = 0; i < n; i++)
        {
            int id = _cutQId[i];
            var mgr = _cutQMgr[i];
            _cutQMgr[i] = null;
            if (_services.Lua.Ready)
            {
                _services.Lua.DoString("rawset(_G,'__stellarMtCutClaim'," + id.ToString(CultureInfo.InvariantCulture) + ")");
                _cutBlkClaimId = id;
                _cutBlkClaimSec = _services.Framework.TimeNow;
            }
            if (mgr != null) CompleteBlocked(mgr, id, _cutQStart[i], _cutQTs[i]);
        }
        // A Play nested in Complete (a caller closure starting the next cutscene) may have queued more: keep those.
        int rest = _cutQCount - n;
        for (int j = 0; j < rest; j++)
        {
            _cutQId[j] = _cutQId[n + j]; _cutQStart[j] = _cutQStart[n + j];
            _cutQTs[j] = _cutQTs[n + j]; _cutQMgr[j] = _cutQMgr[n + j]; _cutQMgr[n + j] = null;
        }
        _cutQCount = rest;
    }

    private void CompleteBlocked(object mgr, int id, float start, long playTs)
    {
        CutHudStart(mgr, id, start, "block");   // before Complete: it unloads the desc the duration is read from
        try { CutsceneBlockPatch.RaisePlayEvent(mgr, id); }
        catch (Exception ex) { _services.Log.Info($"[Cutscene] blocked id={id} OnCutscenePlay raise failed: {ex.InnerException?.Message ?? ex.Message}"); }

        if (CutLuaSaysInFlow(id))
        {
            _cutBlkClaimId = 0;   // the Skip path session claims (and releases) it from here
            _services.Log.Info($"[Cutscene] blocked id={id} is in a flow (lua isInFlow=1) — replaying it for the skip path");
            try { CutsceneBlockPatch.Replay(mgr, id, start); return; }
            catch (Exception ex) { _services.Log.Info($"[Cutscene] blocked id={id} replay failed: {ex.InnerException?.Message ?? ex.Message} — completing instead"); }
        }

        long t0 = Stopwatch.GetTimestamp();
        try
        {
            CutsceneBlockPatch.Complete(mgr, id);
            long t1 = Stopwatch.GetTimestamp();
            _services.Log.Info($"[Cutscene] blocked id={id} completed in {CutTsMs(playTs, t1)} ms " +
                               $"(Complete call {CutTsMs(t0, t1)} ms)");
        }
        catch (Exception ex)
        {
            // Can't un-block; release the claim now so nothing else waits on it.
            _services.Log.Info($"[Cutscene] blocked id={id} Complete FAILED: {ex.InnerException?.Message ?? ex.Message}");
            ReleaseCutClaim(id);
            if (_cutBlkClaimId == id) _cutBlkClaimId = 0;
        }
    }

    private static int CutTsMs(long from, long to) => (int)((to - from) * 1000L / Stopwatch.Frequency);

    // The Lua wrapper parks "id inFlow skipType canSkip" on ON_PLAY_CUTSCENE (cold: one read per blocked cutscene).
    private bool CutLuaSaysInFlow(int id)
    {
        if (!_services.Lua.Ready) return false;
        var info = _services.Lua.ReadGlobalString("__stellarMtCutPlay");
        if (info == null) return false;
        var p = info.Split(' ');
        return p.Length >= 2 && p[1] == "1" && p[0] == id.ToString(CultureInfo.InvariantCulture);
    }

    // 1 Hz (CutsceneTick): release the block/UI-pass claim once ON_STOP has had time to stop the Lua fallback timer.
    private void CutReleaseBlockClaim()
    {
        if (_cutBlkClaimId == 0 || _services.Framework.TimeNow - _cutBlkClaimSec < 1f) return;
        if (_cutBlkClaimId != _cutId) ReleaseCutClaim(_cutBlkClaimId);   // a live Skip session on that id owns it now
        _cutBlkClaimId = 0;
    }

    // Enable-time hook summary (once per ON period, after the Play patch is in).
    private void LogCutHooks(bool already) =>
        _services.Log.Info($"[Cutscene] hooks{(already ? " (already)" : "")}: harmony Play postfix=true, " +
                           CutsceneBlockPatch.Summary() + ", frame skipper=" +
                           (CutscenePlayPatch.FrameInstalled ? "applied" : CutscenePlayPatch.FrameFailed ? "unavailable" : "lazy (on the first skip)"));
}
