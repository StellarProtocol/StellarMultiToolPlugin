using System;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

/// <summary>
/// Reads a cutscene's Timeline length for the "Cutscene skipped" countdown card (Plugin.CutsceneSkip.Hud.cs). Read-only,
/// once per removed cutscene (cold), on the CutsceneManager instance the Play patch already captured:
/// <c>CutsceneManager.cutsceneDict_</c> (private <c>ZDictionary&lt;int, CutsceneDesc&gt;</c>, dump.cs 284183)
/// → <c>get_Item(id)</c> (dump.cs 1628079; shared native instantiation <c>ZDictionary&lt;int, object&gt;.get_Item</c>)
/// → <c>CutsceneDesc.Controller</c> (a CLASS, not a struct — dump.cs 283986/283999)
/// → <c>TimelineController.director</c> (public getter, dump.cs ~284871)
/// → <c>PlayableDirector.duration</c> (double seconds, dump.cs ~1817940).
/// <para>ZDictionary has NO TryGetValue / ContainsKey (only get_Item / enumerators, dump.cs 1626794) and the manager has no
/// desc-by-id getter, so a missing id surfaces as whatever get_Item does natively (presumably a KeyNotFound → caught
/// Il2CppException → "unknown"). Play silently returns for an id that is not in the dict, so for a real Play (block
/// prefix / skip postfix) the desc is there and already loaded: LoadCutsceneGo registers it and the async PlayCutscene
/// path only reaches Play after the load (Cutscene-Skip.md "Native end path").</para>
/// <para>House reflection rules (Framework-Interop-Foundation.md): IL2CPP fields are interop PROPERTIES (FindPropertyUp,
/// never FieldInfo); every getter is bound ONCE into an open-instance delegate on first use; a failed bind is cached
/// (one reason, no retry storm). Nothing here runs per frame.</para>
/// </summary>
internal static class CutsceneDurationReader
{
    private static bool _bound;
    private static string? _bindError;   // non-null = binding failed for good (cached)
    private static Func<object, object?>? _getDict, _getController, _getDirector;
    private static Func<object, int, object?>? _getItem;
    private static Func<object, double>? _getDuration;

    /// <summary>Timeline length in seconds, or -1 with <paramref name="error"/> set. Never throws.</summary>
    public static double Read(object mgr, int id, out string? error)
    {
        error = null;
        if (!_bound && !Bind(mgr.GetType(), out error)) return -1;
        try
        {
            var dict = _getDict!(mgr);
            if (dict == null) { error = "cutsceneDict_ is null"; return -1; }
            object? desc;
            try { desc = _getItem!(dict, id); }
            catch (Exception ex) { error = "id not in cutsceneDict_ (" + (ex.InnerException?.Message ?? ex.Message) + ")"; return -1; }
            if (desc == null) { error = "CutsceneDesc is null"; return -1; }
            var ctrl = _getController!(desc);
            if (ctrl == null) { error = "CutsceneDesc.Controller is null (not loaded)"; return -1; }
            var dir = _getDirector!(ctrl);
            if (dir == null) { error = "TimelineController.director is null"; return -1; }
            return _getDuration!(dir);
        }
        catch (Exception ex)
        {
            error = "read threw: " + (ex.InnerException?.Message ?? ex.Message);
            return -1;
        }
    }

    private static bool Bind(Type mgrType, out string? error)
    {
        if (_bindError != null) { error = _bindError; return false; }
        try
        {
            var dictGet = StellarInterop.FindPropertyUp(mgrType, "cutsceneDict_")?.GetGetMethod(nonPublic: true);
            if (dictGet == null) return Fail("CutsceneManager.cutsceneDict_ getter not found", out error);
            MethodInfo? item = null;
            foreach (var m in dictGet.ReturnType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (m.Name == "get_Item" && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(int)) { item = m; break; }
            if (item == null) return Fail(dictGet.ReturnType.Name + ".get_Item(int) not found", out error);
            var ctrlGet = StellarInterop.FindPropertyUp(item.ReturnType, "Controller")?.GetGetMethod(nonPublic: true);
            if (ctrlGet == null) return Fail("CutsceneDesc.Controller getter not found", out error);
            var dirGet = StellarInterop.FindPropertyUp(ctrlGet.ReturnType, "director")?.GetGetMethod(nonPublic: true);
            if (dirGet == null) return Fail("TimelineController.director getter not found", out error);
            var durGet = StellarInterop.FindPropertyUp(dirGet.ReturnType, "duration")?.GetGetMethod(nonPublic: true);
            if (durGet == null || durGet.ReturnType != typeof(double)) return Fail("PlayableDirector.duration getter not found", out error);

            _getDict       = (Func<object, object?>)BindOpen(nameof(OpenObj0), dictGet);
            _getItem       = (Func<object, int, object?>)BindOpen(nameof(OpenObj1), item);
            _getController = (Func<object, object?>)BindOpen(nameof(OpenObj0), ctrlGet);
            _getDirector   = (Func<object, object?>)BindOpen(nameof(OpenObj0), dirGet);
            _getDuration   = (Func<object, double>)BindOpen(nameof(OpenDouble0), durGet);
        }
        catch (Exception ex) { return Fail("bind failed: " + (ex.InnerException?.Message ?? ex.Message), out error); }
        _bound = true;
        error = null;
        return true;
    }

    private static bool Fail(string why, out string? error) { _bindError = why; error = why; return false; }

    // Open-instance delegate binders. T = the method's DECLARING interop type (a getter may live on a base class).
    private static Delegate BindOpen(string helper, MethodInfo m) =>
        (Delegate)typeof(CutsceneDurationReader).GetMethod(helper, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(m.DeclaringType!).Invoke(null, new object[] { m })!;

    // Reference-type return (CutsceneDesc / TimelineController / PlayableDirector / the dictionary) — return covariance.
    private static Func<object, object?> OpenObj0<T>(MethodInfo m) where T : class
    { var d = (Func<T, object?>)Delegate.CreateDelegate(typeof(Func<T, object?>), m); return o => d((T)o); }

    private static Func<object, int, object?> OpenObj1<T>(MethodInfo m) where T : class
    { var d = (Func<T, int, object?>)Delegate.CreateDelegate(typeof(Func<T, int, object?>), m); return (o, a) => d((T)o, a); }

    private static Func<object, double> OpenDouble0<T>(MethodInfo m) where T : class
    { var d = (Func<T, double>)Delegate.CreateDelegate(typeof(Func<T, double>), m); return o => d((T)o); }
}
