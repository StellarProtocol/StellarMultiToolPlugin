using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

/// <summary>What the plugin does with one <c>CutsceneManager.Play</c> call (see <see cref="CutsceneBlockPatch.Classify"/>).</summary>
internal enum CutPath : byte { Skip, Block, UiPass, Excluded }

/// <summary>
/// "Skip cutscenes" v4 BLOCK path (Plugin.CutsceneSkip.Block.cs, research Knowledge Base\Cutscene-Skip.md "Native end
/// path"). A PREFIX on <c>CutsceneManager.Play(int,float)</c> returns false for world cutscenes, so nothing renders and
/// none of Play's side effects (input ignore, audio state, hiding flags) are applied; the plugin then, on the NEXT tick,
/// raises the manager's <c>OnCutscenePlay</c> event (WaitFadeManager black-mask-out, StreamingManager) and calls
/// <c>Complete(id)</c> (= Stop(id,true,false)+Unload+OnComplete; works when not running and fires every registered end
/// callback: CutScenePlayEnd notify, ON_STOP/ON_FINISH, level_event 9, caller closures).
/// <para>Per-call decision (<see cref="Classify"/>), in order:
/// fades 1001-1003 / victory 5010060x → pass through (excluded);
/// <c>EPFlow.PlayCutscene</c> (dump.cs 91559, calls Play synchronously at 0x4A6CF33) → v3 Skip path (the flow node
/// tracks its own director — blocking would hang it);
/// <c>EPFlow.PlayCutDialogueTimeline</c> (dump.cs 91641, calls Play at 0x4A6F689 — the NPC dialogue background) →
/// pass through (left alone like a UI timeline);
/// <c>ZUiTimelineDisplay</c> timelines → pass through. Their only road to Play is
/// <c>ZUiTimelineDisplay.Update</c> → tail-jmp <c>realPlayTimeline(int)</c> (dump.cs ~148550, 0x4DEBB00; also the Lua
/// wrap's inlined Update 0x45E26B0) → <c>CutsceneManager.PlayCutscene(desc)</c> (async; Play runs after the load). So a
/// prefix on realPlayTimeline marks the id well before Play (8-slot ring, 120 s), plus the display's own
/// <c>curPlayCutsceneId_</c> (set by its Play, zeroed by clearPlayingInfo) as a second signal;
/// CutsceneTable rows with <c>PlayerSyncType≠0</c> or a non-empty <c>EndSyncActorType</c> → Skip path (the end-of-cutscene
/// player placement lives in the timeline); no table row → Skip path; everything else → BLOCK.</para>
/// <para>Safety: the block prefix is installed only if Complete, the OnCutscenePlay delegate, the table columns AND all
/// three marker hooks bound — otherwise every world cutscene keeps the v3 Skip path. Markers and the Play prefix are
/// cold (a few calls a minute); the only per-call work is a ring compare and a cached-per-id table read (reflection the
/// FIRST time an id is seen, cached after, misses included). Marker prefixes take no <c>__instance</c> except
/// realPlayTimeline (one wrapper per UI timeline start — cold).</para>
/// </summary>
internal static class CutsceneBlockPatch
{
    private const string UiType    = "Panda.ZUi.ZUiTimelineDisplay";
    private const string FlowType  = "DreamMaker.Logic.EPFlow";
    private const string TableType = "Bokura.CutsceneTableBase";
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private const long UiMarkMs = 120_000;

    // Row info bits (cached per id). Low byte = CanSkip + 1 (0 = unknown).
    private const int RowFound = 1 << 8, RowPlayerSync = 1 << 9, RowEndSync = 1 << 10;
    private static readonly string[] CanSkipText3 = { "?", "0", "1", "2" };

    public static bool Bound { get; private set; }
    public static string? BindError { get; private set; }
    public static bool UiMarker { get; private set; }
    public static bool FlowMarker { get; private set; }
    public static bool DialogueMarker { get; private set; }
    /// <summary>True once the Play PREFIX is installed (set by <see cref="CutscenePlayPatch.Install"/>).</summary>
    public static bool PrefixInstalled { get; internal set; }

    /// <summary>(CutsceneManager, id, startTime) → true = accepted (Play is then blocked). Called INSIDE Play. Null = off.</summary>
    public static Func<object, int, float, bool>? BlockSink;

    private static Action<object, int>? _complete;
    private static Func<object, object?>? _getPlayEvent;
    private static Action<object, int>? _invokePlayEvent;
    private static Action<object, int, float>? _play;
    private static int _bypassId;            // Replay(): let exactly this Play through (→ Skip path)

    // Markers (game thread only).
    private static readonly int[] _uiIds = new int[8];
    private static readonly long[] _uiTs = new long[8];
    private static int _uiNext;
    private static object? _uiInst;          // the ZUiTimelineDisplay singleton, captured by the realPlayTimeline prefix
    private static Func<object, int>? _uiCurId;
    private static int _flowId, _dialogueId; // set by the EPFlow prefixes, consumed by the nested Play

    // Decision hand-off prefix → postfix sink (same Play call).
    private static int _decId;
    private static CutPath _decPath;
    private static string _decReason = "";

    // CutsceneTable (Bokura.CutsceneTableBase.GetTable(bool) → ZTable.TryGetValue(id, out row, bool)).
    private static MethodInfo? _getTable, _tryGet;
    private static object? _table;
    private static PropertyInfo? _pCanSkip, _pPlayerSync, _pEndSync, _pLen;
    private static readonly Dictionary<int, int> _rowCache = new();

    /// <summary>Binds the block delegates and installs the three marker hooks. Null when the block path is usable.</summary>
    public static string? Prepare(Type mgr, MethodInfo play, Harmony harmony)
    {
        InstallMarkers(harmony);
        try
        {
            MethodInfo? complete = null;
            foreach (var m in mgr.GetMethods(AnyInstance | BindingFlags.DeclaredOnly))
                if (m.Name == "Complete" && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(int)) { complete = m; break; }
            // The private Action<int> backing field of the OnCutscenePlay event = an interop PROPERTY (never a FieldInfo).
            var evProp = StellarInterop.FindPropertyUp(mgr, "OnCutscenePlay");
            var evGet  = evProp?.GetGetMethod(nonPublic: true);
            var invoke = evProp?.PropertyType.GetMethod("Invoke", new[] { typeof(int) });
            if (complete == null || evGet == null || invoke == null)
                return Fail($"Complete={complete != null} OnCutscenePlay getter={evGet != null} Invoke(int)={invoke != null}");
            if (!BindTable(out var why)) return Fail(why);

            _complete        = (Action<object, int>)CutscenePlayPatch.Bind(nameof(CutscenePlayPatch.OpenAction1), mgr, complete);
            _play            = (Action<object, int, float>)CutscenePlayPatch.Bind(nameof(CutscenePlayPatch.OpenActionIF), mgr, play);
            _getPlayEvent    = (Func<object, object?>)CutscenePlayPatch.Bind(nameof(CutscenePlayPatch.OpenObj0), mgr, evGet);
            _invokePlayEvent = (Action<object, int>)CutscenePlayPatch.Bind(nameof(CutscenePlayPatch.OpenAction1), evProp!.PropertyType, invoke);
        }
        catch (Exception ex) { return Fail("bind failed: " + (ex.InnerException?.Message ?? ex.Message)); }
        if (!UiMarker || !FlowMarker || !DialogueMarker)
            return Fail($"marker hooks missing (ui={UiMarker} epflow={FlowMarker} dialogue={DialogueMarker})");
        Bound = true;
        BindError = null;
        return null;
    }

    private static string Fail(string why) { BindError = why; return why; }

    private static void InstallMarkers(Harmony harmony)
    {
        var ui = StellarInterop.FindType(UiType);
        if (ui != null && !UiMarker)
        {
            foreach (var m in ui.GetMethods(AnyInstance | BindingFlags.DeclaredOnly))
            {
                if (m.Name != "realPlayTimeline" || m.GetParameters() is not { Length: 1 } ps || ps[0].ParameterType != typeof(int)) continue;
                try { harmony.Patch(m, prefix: new HarmonyMethod(typeof(CutsceneBlockPatch), nameof(PrefixUiTimeline))); UiMarker = true; }
                catch { }
                break;
            }
            try
            {
                var cur = StellarInterop.FindPropertyUp(ui, "curPlayCutsceneId_")?.GetGetMethod(nonPublic: true);
                if (cur != null && cur.ReturnType == typeof(int))
                    _uiCurId = (Func<object, int>)CutscenePlayPatch.Bind(nameof(CutscenePlayPatch.OpenInt0), ui, cur);
            }
            catch { /* optional second signal */ }
        }
        var flow = StellarInterop.FindType(FlowType);
        if (flow == null) return;
        foreach (var m in flow.GetMethods(AnyInstance | BindingFlags.DeclaredOnly))
        {
            var ps = m.GetParameters();
            if (ps.Length != 2 || ps[0].ParameterType != typeof(int)) continue;
            try
            {
                if (!FlowMarker && m.Name == "PlayCutscene" && ps[1].ParameterType == typeof(float))
                { harmony.Patch(m, prefix: new HarmonyMethod(typeof(CutsceneBlockPatch), nameof(PrefixFlow))); FlowMarker = true; }
                else if (!DialogueMarker && m.Name == "PlayCutDialogueTimeline" && ps[1].ParameterType == typeof(bool))
                { harmony.Patch(m, prefix: new HarmonyMethod(typeof(CutsceneBlockPatch), nameof(PrefixDialogue))); DialogueMarker = true; }
            }
            catch { }
        }
    }

    private static bool BindTable(out string why)
    {
        why = "";
        var t = StellarInterop.FindType(TableType);
        if (t == null) { why = TableType + " not found"; return false; }
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            if (m.Name == "GetTable" && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(bool)) { _getTable = m; break; }
        _pCanSkip    = t.GetProperty("CanSkip", BindingFlags.Public | BindingFlags.Instance);
        _pPlayerSync = t.GetProperty("PlayerSyncType", BindingFlags.Public | BindingFlags.Instance);
        _pEndSync    = t.GetProperty("EndSyncActorType", BindingFlags.Public | BindingFlags.Instance);
        // Int32Array.Length overrides TableArray<int>.Length → look it up DeclaredOnly, walking up (no AmbiguousMatch).
        for (var x = _pEndSync?.PropertyType; x != null && _pLen == null; x = x.BaseType)
        {
            var p = x.GetProperty("Length", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.PropertyType == typeof(int)) _pLen = p;
        }
        if (_getTable != null && _pCanSkip != null && _pPlayerSync != null && _pEndSync != null && _pLen != null) return true;
        why = $"CutsceneTable columns: GetTable={_getTable != null} CanSkip={_pCanSkip != null} PlayerSyncType={_pPlayerSync != null} " +
              $"EndSyncActorType={_pEndSync != null} Length={_pLen != null}";
        return false;
    }

    /// <summary>One-line hook summary for the enable log.</summary>
    public static string Summary() =>
        $"block prefix={PrefixInstalled}" + (PrefixInstalled ? "" : $" ({BindError ?? "not bound"}) — every world cutscene uses the skip path") +
        $", ui-timeline marker (ZUiTimelineDisplay.realPlayTimeline)={UiMarker} curPlayCutsceneId_={_uiCurId != null}" +
        $", epflow markers (PlayCutscene={FlowMarker}, PlayCutDialogueTimeline={DialogueMarker})";

    // ── Decision ─────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Classifies a Play call. <paramref name="allowBlock"/> false = the block path is unavailable (→ Skip
    /// "fallback"). Consumes the EPFlow marks. <paramref name="reason"/> is always a literal (no allocation).</summary>
    public static CutPath Classify(int id, bool allowBlock, out string reason)
    {
        if (id >= 1001 && id <= 1003)             { reason = "fade";     return CutPath.Excluded; }
        if (id == 50100601 || id == 50100602)     { reason = "victory";  return CutPath.Excluded; }
        if (_flowId == id)     { _flowId = 0;     reason = "flow";       return CutPath.Skip; }
        if (_dialogueId == id) { _dialogueId = 0; reason = "dialogue";   return CutPath.UiPass; }
        if (IsUiMarked(id))                       { reason = "ui";       return CutPath.UiPass; }
        if (!allowBlock)                          { reason = "fallback"; return CutPath.Skip; }
        int row = RowInfo(id);
        if (row < 0 || (row & RowFound) == 0)     { reason = "fallback"; return CutPath.Skip; }   // no table / row
        if ((row & RowPlayerSync) != 0)           { reason = "playersync"; return CutPath.Skip; }
        if ((row & RowEndSync) != 0)              { reason = "endsync";  return CutPath.Skip; }
        reason = "world";
        return CutPath.Block;
    }

    /// <summary>The prefix's decision for this Play call, if it made one (consumed).</summary>
    public static bool TakeDecision(int id, out CutPath path, out string reason)
    {
        path = _decPath; reason = _decReason;
        if (_decId != id) return false;
        _decId = 0;
        return true;
    }

    /// <summary>CutsceneTable CanSkip as text ("0"/"1"/"2"/"?"), cached per id.</summary>
    public static string CanSkipText(int id)
    {
        int row = Bound ? RowInfo(id) : -1;
        return row < 0 ? "?" : CanSkipText3[row & 3];
    }

    private static bool IsUiMarked(int id)
    {
        long now = Environment.TickCount64;
        for (int i = 0; i < _uiIds.Length; i++)
            if (_uiIds[i] == id && now - _uiTs[i] < UiMarkMs) { _uiTs[i] = now; return true; }
        var inst = _uiInst;
        if (inst != null && _uiCurId != null)
        {
            try { if (_uiCurId(inst) == id) return true; } catch { _uiInst = null; }
        }
        return false;
    }

    // Cached per id (misses too); -1 = table not loaded yet (not cached → asked again next time).
    private static int RowInfo(int id)
    {
        if (_rowCache.TryGetValue(id, out var v)) return v;
        int info = 0;
        try
        {
            _table ??= _getTable?.Invoke(null, new object[] { false });
            if (_table == null) return -1;
            if (_tryGet == null)
                foreach (var m in _table.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    if (m.Name == "TryGetValue" && m.GetParameters().Length == 3) { _tryGet = m; break; }
            if (_tryGet == null) return -1;
            var args = new object?[] { id, null, false };   // errorWhenNotFound = false: a miss must not log a game error
            if (_tryGet.Invoke(_table, args) is true && args[1] is { } row)
            {
                info = RowFound;
                if (_pCanSkip!.GetValue(row) is int cs && cs >= 0 && cs <= 2) info |= cs + 1;
                if (_pPlayerSync!.GetValue(row) is int ps && ps != 0) info |= RowPlayerSync;
                var arr = _pEndSync!.GetValue(row);
                if (arr != null && _pLen!.GetValue(arr) is int n && n > 0) info |= RowEndSync;
            }
        }
        catch { return -1; }
        _rowCache[id] = info;
        return info;
    }

    // ── Actions (plugin tick, never inside Play) ──────────────────────────────────────────────────────────────────────

    /// <summary>Raises the manager's private OnCutscenePlay(id) event (null-safe: no subscribers → nothing).</summary>
    public static void RaisePlayEvent(object mgr, int id)
    {
        var d = _getPlayEvent!(mgr);
        if (d != null) _invokePlayEvent!(d, id);
    }

    public static void Complete(object mgr, int id) => _complete!(mgr, id);

    /// <summary>Plays a blocked id for real (the prefix lets exactly this call through → postfix → Skip path, reason flow).</summary>
    public static void Replay(object mgr, int id, float start)
    {
        _bypassId = id;
        try { _play!(mgr, id, start); }
        finally { _bypassId = 0; }
    }

    // ── Patches ──────────────────────────────────────────────────────────────────────────────────────────────────────

    // CutsceneManager.Play PREFIX (game thread, cold). false = Play is skipped (Harmony still runs the postfix, which
    // sees the decision and stands down).
    private static bool PrefixPlay(object __instance, int __0, float __1)
    {
        var sink = BlockSink;
        if (sink == null || __instance == null) return true;
        int id = __0;
        try
        {
            if (_bypassId == id) { _bypassId = 0; SetDecision(id, CutPath.Skip, "flow"); return true; }
            var path = Classify(id, true, out var reason);
            if (path == CutPath.Block && !sink(__instance, id, __1)) { path = CutPath.Skip; reason = "fallback"; }
            SetDecision(id, path, reason);
            return path != CutPath.Block;
        }
        catch { _decId = 0; return true; /* never throw into the game's Play; the postfix re-classifies (no block) */ }
    }

    private static void SetDecision(int id, CutPath path, string reason) { _decId = id; _decPath = path; _decReason = reason; }

    // ZUiTimelineDisplay.realPlayTimeline(int) PREFIX — marks the id as UI-owned before its async load reaches Play.
    private static void PrefixUiTimeline(object __instance, int __0)
    {
        _uiIds[_uiNext] = __0;
        _uiTs[_uiNext] = Environment.TickCount64;
        _uiNext = (_uiNext + 1) & 7;
        if (__instance != null) _uiInst = __instance;
    }

    // EPFlow.PlayCutscene(int,float) / PlayCutDialogueTimeline(int,bool) PREFIXES — the nested Play consumes the mark.
    private static void PrefixFlow(int __0) => _flowId = __0;
    private static void PrefixDialogue(int __0) => _dialogueId = __0;
}
