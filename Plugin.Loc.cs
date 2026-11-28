using System;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// Localized text (CLAUDE.md Rule 10, Plugin-Localization-i18n.md): every user-facing string is an `mt.*` key in ALL
// Lang/*.json (en, ja, ko, th, id, fil — the framework auto-discovers the embedded catalogs, no register call).
// Plain labels are `L(key)` Funcs — ILocalization.T hands back the catalog's own string instance, so a poll allocates
// nothing and a live language switch shows on the next refresh. Text COMPOSED from catalog strings (counts, " · "
// suffixes, upper-cased captions) is cached and rebuilt only when its inputs change or _langGen moves (bumped by
// LanguageChanged) — never per refresh (Plugin-Performance-Rules §7). Window titles: WindowSpec.TitleProvider.
public sealed partial class Plugin
{
    private ILocalization _loc = null!;   // set FIRST in the ctor: every Init* builds windows that read it
    private int _langGen;                 // bumped on every live language switch; the caches below compare against it

    private void InitLocalization()
    {
        _loc = _services.Localization;
        _loc.LanguageChanged += OnLanguageChanged;
    }

    private void DisposeLocalization()
    {
        try { _loc.LanguageChanged -= OnLanguageChanged; } catch { }
    }

    private void OnLanguageChanged()
    {
        _langGen++;
        // The windows' refresh would pick it up anyway; this just makes the switch land on the next frame.
        foreach (var w in _windows)
            try { w.MarkDirty(); } catch { }
    }

    // A live label for a catalog key.
    private Func<string> L(string key) => () => _loc.T(key);

    // Upper-cased view of a live label (house-style captions). Re-upper-cases only when the source hands back a different
    // string instance (a language switch, or a caption that changed) — a poll of an unchanged caption allocates nothing.
    private static Func<string> Upper(Func<string> src)
    {
        string? last = null;
        string up = "";
        return () =>
        {
            var s = src();
            if (!ReferenceEquals(s, last)) { last = s; up = s.ToUpperInvariant(); }
            return up;
        };
    }

    // A string composed from catalog text and ONE int of state (a count, a mode, a packed case code): rebuilt only when
    // the int or the language generation changes, so a poll hands back the same instance.
    private sealed class LocByInt
    {
        private readonly Func<int, string> _build;
        private int _gen = -1, _key;
        private string _s = string.Empty;

        public LocByInt(Func<int, string> build) => _build = build;

        public string Get(int gen, int key)
        {
            if (gen != _gen || key != _key) { _gen = gen; _key = key; _s = _build(key); }
            return _s;
        }
    }

    // Same, keyed on a string reference + an int (a uid / player name + a flag). Reference compare: the inputs are
    // cached strings (resolver entries, the looked-up uid), so an unchanged input is the same instance.
    private sealed class LocByRef
    {
        private readonly Func<string, int, string> _build;
        private int _gen = -1, _key;
        private string? _ref;
        private string _s = string.Empty;

        public LocByRef(Func<string, int, string> build) => _build = build;

        public string Get(int gen, string r, int key)
        {
            if (gen != _gen || key != _key || !ReferenceEquals(r, _ref)) { _gen = gen; _key = key; _ref = r; _s = _build(r, key); }
            return _s;
        }
    }
}
