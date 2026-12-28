using System;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

/// <summary>
/// "Skip cutscenes" main path (Plugin.CutsceneSkip.cs, research Knowledge Base\Cutscene-Skip.md). A POSTFIX on
/// <c>Panda.ZGame.Timeline.CutsceneManager.Play(int id, float startTime)</c> (dump.cs 284278) — the same method the
/// framework's PandaPhotoModeProbe hooks for its cutscene signal, so it is known to be patchable. Plain value params
/// (no <c>in</c> struct → no trampoline crash; never patch <c>afterPlay(in CutsceneDesc)</c> / <c>SetCallBack(in …)</c>).
/// The postfix only hands (instance, id, start) to <see cref="Sink"/>; for the cutscenes the plugin SKIPS (v3 path) it
/// ends the cutscene a tick later through the game's own Skip(id). v4 (2026-12-15) adds a blocking PREFIX on the same
/// method (<see cref="CutsceneBlockPatch"/>) for plain world cutscenes — safe only because the plugin then replays the
/// end path itself (OnCutscenePlay event + Complete(id) next tick); a bare "return false" would leave no CutScenePlayEnd
/// notify, no ON_FINISH_CUTSCENE and hung flows. The prefix is patched only when every delegate it needs bound.
/// Reflection is resolved ONCE at install into open-instance delegates (Skip / IsLoadingOrRunning / InCutscene /
/// CurrentRunningCutsceneId) — no per-call lookup. Play is cold (a few calls per minute at most), so the patch stays
/// installed; enable/disable is state-based (<see cref="Sink"/> null = pass-through). IHarmonyHost unpatches on dispose.
/// <para>FRAME SKIPPER (2026-12-15): Skip(id) does nothing while the cutscene is still LOADING (test: id=1066 needed 4
/// calls at ~0.3 s spacing, ~1.05 s; the cutscene was visible between the load finishing and the next retry). So while a
/// skip is pending, a POSTFIX on <c>CutsceneManager.Update(float)</c> (dump.cs 284296 — the manager's own IUpdate tick,
/// plain float param) re-issues Skip(id) EVERY FRAME until IsLoadingOrRunning(id) is false → the skip lands on the first
/// frame the loaded Timeline can be ended. Update is HOT (every frame, forever once patched) → LAZY-installed on the first
/// skip (Framework-Interop-Foundation.md "LAZY-INSTALL hot-method patches"), never unpatched at runtime. Idle cost = one
/// static int compare; no <c>__instance</c> param (→ no per-frame IL2CPP wrapper allocation — the instance is the one
/// cached from Play). Armed: 2-3 native calls per frame through the cached delegates, zero managed allocation.</para>
/// </summary>
internal static class CutscenePlayPatch
{
    private const string MgrType = "Panda.ZGame.Timeline.CutsceneManager";
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    public static bool Installed { get; private set; }
    /// <summary>True once the type was found but Play/Skip could not be bound — retrying cannot help.</summary>
    public static bool Failed { get; private set; }

    /// <summary>(CutsceneManager instance, id, startTime). Null = feature off; set/cleared by the plugin on the main thread.</summary>
    public static Action<object, int, float>? Sink;

    // Bound once at install. Instance = the CutsceneManager wrapper the postfix received.
    public static Action<object, int>? Skip;
    public static Func<object, int, bool>? IsLoadingOrRunning;
    public static Func<object, bool>? InCutscene;
    public static Func<object, int>? CurrentId;
    public static Func<object, int, bool>? IsRunning;   // optional (diagnostics: when the load finished)

    // ── Frame skipper. Main thread only: armed/disarmed by the plugin tick, run by the Update postfix. ──
    public static bool FrameInstalled { get; private set; }
    public static bool FrameFailed { get; private set; }
    private static MethodInfo? _update;
    private static object? _frameMgr;
    private static int _frameId;               // 0 = idle (the only check the postfix makes when nothing is pending)
    /// <summary>Skip calls the postfix made for the armed id.</summary>
    public static int FrameCalls;
    /// <summary>Postfix runs while armed — the plugin tick compares it between ticks to detect a patch that never fires.</summary>
    public static int FrameHits;
    /// <summary>Stopwatch timestamps (0 = not yet): first frame IsRunning(id) was true / first frame the cutscene was gone.</summary>
    public static long FrameRunningTs, FrameEndedTs;
    public static bool FrameArmed => _frameId != 0;

    /// <summary>Returns null on success (or already installed), else a reason. A "type not found" is retryable — the
    /// hot-update assembly may load after the plugin ctor and StellarInterop does not cache misses.</summary>
    public static string? Install(Harmony harmony)
    {
        if (Installed) return null;
        if (Failed) return "previous install failed";
        var t = StellarInterop.FindType(MgrType);
        if (t == null) return "type not found (yet)";

        MethodInfo? play = null, skip = null, running = null, isRun = null, update = null;
        foreach (var m in t.GetMethods(AnyInstance | BindingFlags.DeclaredOnly))
        {
            if (m.IsGenericMethodDefinition) continue;
            var ps = m.GetParameters();
            // Match by name AND param types (not arity alone — Framework-Interop-Foundation.md §1 keep-a-hand-scan rule).
            if (m.Name == "Play" && ps.Length == 2 && ps[0].ParameterType == typeof(int) && ps[1].ParameterType == typeof(float)) play = m;
            else if (m.Name == "Skip" && ps.Length == 1 && ps[0].ParameterType == typeof(int)) skip = m;
            else if (m.Name == "IsLoadingOrRunning" && ps.Length == 1 && ps[0].ParameterType == typeof(int) && m.ReturnType == typeof(bool)) running = m;
            else if (m.Name == "IsRunning" && ps.Length == 1 && ps[0].ParameterType == typeof(int) && m.ReturnType == typeof(bool)) isRun = m;
            else if (m.Name == "Update" && ps.Length == 1 && ps[0].ParameterType == typeof(float) && m.ReturnType == typeof(void)) update = m;
        }
        if (play == null || skip == null || running == null)
        {
            Failed = true;
            return $"method missing: Play={play != null} Skip={skip != null} IsLoadingOrRunning={running != null}";
        }
        try
        {
            Skip               = (Action<object, int>)Bind(nameof(OpenAction1), t, skip);
            IsLoadingOrRunning = (Func<object, int, bool>)Bind(nameof(OpenBool1), t, running);
            var inCut = StellarInterop.FindPropertyUp(t, "InCutscene")?.GetGetMethod(nonPublic: true);
            var curId = StellarInterop.FindPropertyUp(t, "CurrentRunningCutsceneId")?.GetGetMethod(nonPublic: true);
            // Diagnostics only (the give-up line) — optional.
            if (inCut != null && inCut.ReturnType == typeof(bool)) InCutscene = (Func<object, bool>)Bind(nameof(OpenBool0), t, inCut);
            if (curId != null && curId.ReturnType == typeof(int)) CurrentId = (Func<object, int>)Bind(nameof(OpenInt0), t, curId);
            if (isRun != null) IsRunning = (Func<object, int, bool>)Bind(nameof(OpenBool1), t, isRun);
            // v4 block path: markers + delegates first; the prefix goes on only if all of them bound (else v3 skip path).
            bool block = CutsceneBlockPatch.Prepare(t, play, harmony) == null;
            harmony.Patch(play,
                prefix: block ? new HarmonyMethod(typeof(CutsceneBlockPatch), "PrefixPlay") : null,
                postfix: new HarmonyMethod(typeof(CutscenePlayPatch), nameof(PostfixPlay)));
            CutsceneBlockPatch.PrefixInstalled = block;
        }
        catch (Exception ex)
        {
            Failed = true;
            return "bind/patch failed: " + (ex.InnerException?.Message ?? ex.Message);
        }
        _update = update;
        if (update == null) FrameFailed = true;   // no per-frame hook → the plugin tick keeps skipping on its own
        Installed = true;
        return null;
    }

    /// <summary>Patches CutsceneManager.Update once (on the first skip). Null on success, else a reason (FrameFailed set).</summary>
    public static string? EnsureFramePatch(Harmony harmony)
    {
        if (FrameInstalled) return null;
        if (FrameFailed || _update == null) return "Update(float) not found";
        try { harmony.Patch(_update, postfix: new HarmonyMethod(typeof(CutscenePlayPatch), nameof(PostfixUpdate))); }
        catch (Exception ex)
        {
            FrameFailed = true;
            return "patch failed: " + (ex.InnerException?.Message ?? ex.Message);
        }
        FrameInstalled = true;
        return null;
    }

    /// <summary>Arms the per-frame Skip(id) for this cutscene and resets the counters; <paramref name="mgr"/> null disarms.</summary>
    public static void ArmFrameSkip(object? mgr, int id)
    {
        _frameId = 0;
        _frameMgr = mgr;
        FrameCalls = FrameHits = 0;
        FrameRunningTs = FrameEndedTs = 0;
        if (mgr != null) _frameId = id;
    }

    // Every frame once patched. Idle: one static compare. Armed: IsLoadingOrRunning [+ IsRunning until seen] + Skip.
    private static void PostfixUpdate()
    {
        int id = _frameId;
        if (id == 0) return;
        var mgr = _frameMgr!;
        try
        {
            FrameHits++;
            if (!IsLoadingOrRunning!(mgr, id))
            {
                FrameEndedTs = Stopwatch.GetTimestamp();
                _frameId = 0;   // done — the plugin tick sees FrameEndedTs and logs the outcome
                return;
            }
            if (FrameRunningTs == 0 && IsRunning != null && IsRunning(mgr, id)) FrameRunningTs = Stopwatch.GetTimestamp();
            FrameCalls++;
            Skip!(mgr, id);
        }
        catch { _frameId = 0; /* never throw into the game's Update; the plugin tick keeps retrying on its own */ }
    }

    // Runs inside Play on the game thread. O(1): one null check + the sink call; the sink only records + schedules.
    private static void PostfixPlay(object __instance, int __0, float __1)
    {
        var sink = Sink;
        if (sink == null || __instance == null) return;
        try { sink(__instance, __0, __1); }
        catch { /* never throw into the game's Play */ }
    }

    // Open-instance delegate binders (also used by CutsceneBlockPatch). T = the declaring interop type.
    internal static Delegate Bind(string helper, Type t, MethodInfo m) =>
        (Delegate)typeof(CutscenePlayPatch).GetMethod(helper, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(t).Invoke(null, new object[] { m })!;

    internal static Action<object, int> OpenAction1<T>(MethodInfo m) where T : class
    { var d = (Action<T, int>)Delegate.CreateDelegate(typeof(Action<T, int>), m); return (o, a) => d((T)o, a); }

    internal static Action<object, int, float> OpenActionIF<T>(MethodInfo m) where T : class
    { var d = (Action<T, int, float>)Delegate.CreateDelegate(typeof(Action<T, int, float>), m); return (o, a, b) => d((T)o, a, b); }

    internal static Func<object, int, bool> OpenBool1<T>(MethodInfo m) where T : class
    { var d = (Func<T, int, bool>)Delegate.CreateDelegate(typeof(Func<T, int, bool>), m); return (o, a) => d((T)o, a); }

    internal static Func<object, bool> OpenBool0<T>(MethodInfo m) where T : class
    { var d = (Func<T, bool>)Delegate.CreateDelegate(typeof(Func<T, bool>), m); return o => d((T)o); }

    internal static Func<object, int> OpenInt0<T>(MethodInfo m) where T : class
    { var d = (Func<T, int>)Delegate.CreateDelegate(typeof(Func<T, int>), m); return o => d((T)o); }

    // Getter returning a reference type (e.g. the Il2CppSystem.Action<int> event field) — return-type covariance.
    internal static Func<object, object?> OpenObj0<T>(MethodInfo m) where T : class
    { var d = (Func<T, object?>)Delegate.CreateDelegate(typeof(Func<T, object?>), m); return o => d((T)o); }
}
