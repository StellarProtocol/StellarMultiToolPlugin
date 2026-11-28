using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Plugins;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// UI for the per-player band-instrument mute (see InstrumentMutePatch for the mechanism).
//
// Two lists, matching the two things being tracked:
//   • "Hearing now" — auto-populated from incoming notes. Anyone busking nearby shows up without being targeted or
//     named. Click a row to add them to the rule set.
//   • "Muted" / "Allowed" — the durable rule set, persisted to config. Always listed in full, whether or not those
//     players are around, so a mute is always undoable. Click a row to remove it.
public sealed partial class Plugin
{
    private IWindowControl _bandMuteWindow = null!;

    private bool  _bandMuteEnabled;
    private bool  _bandMuteAll;
    private float _bandMuteTick;

    private const float BandMuteTickInterval = 1.0f;

    // Mode dropdown: index 0 = Blacklist (default), index 1 = Whitelist — maps to _bandMuteAll false/true. The options
    // array is rebuilt only on a language switch (the Options Func is polled).
    private string[] _bandMuteModeOptions = Array.Empty<string>();
    private int _bandMuteModeGen = -1;

    private string[] BandMuteModeOptions()
    {
        if (_bandMuteModeGen != _langGen)
        {
            _bandMuteModeGen = _langGen;
            _bandMuteModeOptions = new[] { _loc.T("mt.bandmute.mode.blacklist"), _loc.T("mt.bandmute.mode.whitelist") };
        }
        return _bandMuteModeOptions;
    }

    // ── setup (absorbed from the host plugin's ctor/Dispose) ──────────────────────────────────────────────────────
    // Config is restored BEFORE the patch goes live so a persisted rule set is already in force the first time a
    // note arrives — otherwise a muted player would be audible until the first tick. Ends by registering the
    // band-mute sub-menu window (opened from the hub button, no launcher tile of its own).
    private void InitBandMute()
    {
        _bandMuteEnabled = _cfg.Get<bool>("band_mute_enabled", false);
        _bandMuteAll     = _cfg.Get<bool>("band_mute_all",     false);

        var picks = _cfg.Get<List<BandMutePick>>("band_mute_picks", null);
        if (picks is { Count: > 0 })
        {
            InstrumentMutePatch.LoadPicks(picks);
        }
        else
        {
            // Migrate the older packed-string key forward, then re-save as JSON so this only ever happens once.
            InstrumentMutePatch.LoadLegacyNames(_cfg.Get<string>("band_mute_names", ""));
            // Staged only — the constructor's single post-Init save persists it (Plugin.cs _cfgLoadDirty).
            if (InstrumentMutePatch.Picks().Count > 0)
            {
                _cfg.Set("band_mute_picks", InstrumentMutePatch.Picks());
                _cfgLoadDirty = true;
            }
        }

        InstrumentMutePatch.Enabled       = _bandMuteEnabled;
        InstrumentMutePatch.MuteAllOthers = _bandMuteAll;
        PlayerNameResolver.Init(_services);
        InstrumentMutePatch.Install(_services.Harmony.Create(), _services.Log.Info,
            () => _services.CombatSnapshot.LocalEntityId.Value);
        _services.Log.Info($"[MultiTool] name resolver: {PlayerNameResolver.Status()}");
        _services.Framework.Update += OnBandMuteUpdate;

        _bandMuteWindow = RegisterWindow("multitool.bandmute", "mt.window.bandmute", 1, BuildBandMuteRoot());
    }

    private void DisposeBandMute()
    {
        try { _services.Framework.Update -= OnBandMuteUpdate; } catch { }
        InstrumentMutePatch.Uninstall();
    }

    // Runs whether or not the mute window is open. A pick restored from config by NAME is dormant until that name
    // resolves to a live uuid, so leaving this to the UI meant a restored mute did nothing until you happened to
    // open the window. (Picks restored by uuid bite immediately and don't need this.)
    private void OnBandMuteUpdate(float dt)
    {
        if (!_bandMuteEnabled) return;
        _bandMuteTick += dt;
        if (_bandMuteTick < BandMuteTickInterval) return;
        _bandMuteTick = 0f;
        try
        {
            InstrumentMutePatch.ResolveNames();
            // A pick that just learned its name (or uuid) must be written back, or the completed entry would exist
            // only in memory and be lost on exit — leaving a nameless "#1234…" row forever.
            if (InstrumentMutePatch.PicksDirty)
            {
                InstrumentMutePatch.ClearPicksDirty();
                SaveBandMutePicks();
            }
        }
        catch (Exception ex) { _services.Log.Warning($"[BandMute] resolve tick: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    // Layout per the approved mockup (multitool-tools.html): header (icon + title + the hub card's live status, which
    // replaced the old bottom "Active — …/Off — …" sentence), description, then three dark panels (Plugin.Style.cs).
    // The empty-list wording lives in the panel caption's right-hand hint.
    private HudElement BuildBandMuteRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(BandMuteIconPng, "mt.tool.bandmute", BandMuteStatus()),
        new TextElement(L("mt.bandmute.desc"),
            Color: () => (ColorRgba?)_services.Theme.Colors.TextMuted),

        SectionPanel(null, null,
            new RowElement(new HudElement[]
            {
                new ToggleElement(Label: () => "", Get: () => _bandMuteEnabled, Set: OnBandMuteToggle),
                new TextElement(L("mt.bandmute.enable")),
                new SpacerElement(0f),   // flexible: Mode + dropdown right-aligned on the same row
                // Blacklist (default) = mute only the listed players; Whitelist = mute everyone EXCEPT the listed
                // players. index 0/1 maps to _bandMuteAll false/true, routed through the existing toggle handler.
                new TextElement(L("mt.bandmute.mode")),
                new DropdownElement(
                    Selected: () => _bandMuteAll ? 1 : 0,
                    Options:  BandMuteModeOptions,
                    OnSelect: i => OnBandMuteAllToggle(i == 1),
                    Width:    140f)
                {
                    Style = DropdownStyle.Pill,   // house-style pill trigger + list (framework ≥ 2.28.0)
                },
            }, Gap: 6f)),

        // ── who is audible right now ──
        SectionPanel(L("mt.bandmute.hearing"),
            () => _loc.T(MuteHeard().Count == 0 ? "mt.bandmute.hearing.empty"
                : _bandMuteAll ? "mt.bandmute.hearing.clickAllow" : "mt.bandmute.hearing.clickMute"),
            new VirtualListElement(
                Count:     () => MuteHeard().Count,
                RowHeight: 22f,
                Pool:      BuildMuteHeardPool(),
                OnWindow:  first => _muteHeardFirst = first,
                Height:    132f),
            NeutralButton(L("mt.bandmute.clearHeard"), InstrumentMutePatch.ForgetAll)),

        // ── the durable rule set ──
        SectionPanel(BandMutePicksCaption,
            () => _loc.T(InstrumentMutePatch.Picks().Count == 0
                ? (_bandMuteAll ? "mt.bandmute.list.emptyAll" : "mt.bandmute.list.empty")
                : "mt.bandmute.list.clickRemove"),
            new VirtualListElement(
                Count:     () => InstrumentMutePatch.Picks().Count,
                RowHeight: 22f,
                Pool:      BuildMutePickPool(),
                OnWindow:  first => _mutePickFirst = first,
                Height:    110f),
            // Live label (mode-dependent); full panel width, so the Bubble's width never follows the label.
            NeutralButton(() => _loc.T(_bandMuteAll ? "mt.bandmute.clearAllow" : "mt.bandmute.unmuteAll"), ClearBandMutePicks)),
    }, Gap: 8f);

    // Live status line, shared by the hub card and this window's header (one builder → they can't drift).
    private HudElement BandMuteStatus() => new TextElement(BandMuteStatusText,
        Color: () => _bandMuteEnabled ? StatusOn : MutedColor(), NoWrap: true);

    // Composed strings cached on (state, language): both Funcs are polled every refresh. Key = count × 2 + mode bit.
    private LocByInt? _bandMuteStatusCache, _bandMutePicksCaption;

    private string BandMuteStatusText()
    {
        if (!_bandMuteEnabled) return _loc.T("mt.bandmute.status.off");
        _bandMuteStatusCache ??= new LocByInt(k => (k & 1) != 0
            ? _loc.TFormat("mt.bandmute.status.allExcept", k >> 1)
            : _loc.TFormat("mt.bandmute.status.muted", k >> 1));
        return _bandMuteStatusCache.Get(_langGen, InstrumentMutePatch.Picks().Count * 2 + (_bandMuteAll ? 1 : 0));
    }

    // "Muted (N)" / "Allowed (N)" (upper-cased by SectionPanel).
    private string BandMutePicksCaption()
    {
        _bandMutePicksCaption ??= new LocByInt(k =>
            _loc.TFormat((k & 1) != 0 ? "mt.bandmute.allowed" : "mt.bandmute.muted", k >> 1));
        return _bandMutePicksCaption.Get(_langGen, InstrumentMutePatch.Picks().Count * 2 + (_bandMuteAll ? 1 : 0));
    }

    // ── toggles ───────────────────────────────────────────────────────────────────────────────────────────────
    private void OnBandMuteToggle(bool on)
    {
        _bandMuteEnabled = on;
        InstrumentMutePatch.Enabled = on;
        _cfg.Set<bool>("band_mute_enabled", on);
        _cfg.Save();
    }

    private void OnBandMuteAllToggle(bool on)
    {
        _bandMuteAll = on;
        InstrumentMutePatch.MuteAllOthers = on;
        _cfg.Set<bool>("band_mute_all", on);
        _cfg.Save();
    }

    private void SaveBandMutePicks()
    {
        _cfg.Set("band_mute_picks", InstrumentMutePatch.Picks());
        _cfg.Save();
    }

    private void ClearBandMutePicks()
    {
        InstrumentMutePatch.ClearPicks();
        SaveBandMutePicks();
    }

    // ── list 1: hearing now ───────────────────────────────────────────────────────────────────────────────────
    // Snapshot() allocates and sorts, and every element getter runs per frame, so the list is cached on a short
    // throttle rather than rebuilt per poll.
    private const int    MutePoolSize  = 8;    // ≈ visible rows (132/22 = 6) + margin
    private const int    PickPoolSize  = 7;    // ≈ visible rows (110/22 = 5) + margin
    private const double MuteRefreshMs = 250;

    private List<InstrumentMutePatch.Performer> _muteHeard = new();
    private DateTime _muteHeardAt;
    private int      _muteHeardFirst;
    private int      _mutePickFirst;

    private List<InstrumentMutePatch.Performer> MuteHeard()
    {
        var now = DateTime.UtcNow;
        if ((now - _muteHeardAt).TotalMilliseconds >= MuteRefreshMs)
        {
            _muteHeard   = InstrumentMutePatch.Snapshot();
            _muteHeardAt = now;
        }
        return _muteHeard;
    }

    private HudElement[] BuildMuteHeardPool()
    {
        var pool = new HudElement[MutePoolSize];
        for (int s = 0; s < MutePoolSize; s++)
        {
            int slot = s;
            pool[s] = new SelectableElement(
                new TextElement(() => MuteHeardLabel(slot), Color: () => MuteHeardColor(slot)),
                OnClick:  () => ToggleBandMutePick(_muteHeardFirst + slot),
                Selected: () =>
                {
                    var list = MuteHeard();
                    int i = _muteHeardFirst + slot;
                    return i < list.Count && InstrumentMutePatch.IsPicked(list[i].Uuid);
                });
        }
        return pool;
    }

    private void ToggleBandMutePick(int idx)
    {
        var list = MuteHeard();
        if (idx < 0 || idx >= list.Count) return;
        InstrumentMutePatch.TogglePick(list[idx].Uuid);
        SaveBandMutePicks();
    }

    // Per pool slot: the last composed row and what it was built from, so a poll of an unchanged row (same performer,
    // count, age bucket and language) hands back the same string instead of formatting one per frame.
    private sealed class HeardRowCache
    {
        public long Uuid; public string? Name; public bool Muted; public int Count, When, Gen = -1;
        public string Text = "";
    }

    private readonly HeardRowCache[] _muteHeardRows = NewHeardRowCaches();

    private static HeardRowCache[] NewHeardRowCaches()
    {
        var a = new HeardRowCache[MutePoolSize];
        for (int i = 0; i < a.Length; i++) a[i] = new HeardRowCache();
        return a;
    }

    private string MuteHeardLabel(int slot)
    {
        var list = MuteHeard();
        int i = _muteHeardFirst + slot;
        if (i < 0 || i >= list.Count) return "";

        var    p     = list[i];
        bool   muted = _bandMuteEnabled && InstrumentMutePatch.IsMuted(p.Uuid);
        int    count = muted ? p.Blocked : p.Notes;
        double age   = (DateTime.UtcNow - p.LastHeardUtc).TotalSeconds;
        // Age bucket: -1 = playing, 2..89 = seconds, 1000 + n = minutes (so seconds and minutes never collide).
        int    when  = age < 2 ? -1 : age < 90 ? (int)Math.Round(age) : 1000 + (int)Math.Round(age / 60);
        var c = _muteHeardRows[slot];
        if (c.Gen == _langGen && c.Uuid == p.Uuid && ReferenceEquals(c.Name, p.Name) && c.Muted == muted
            && c.Count == count && c.When == when) return c.Text;
        c.Gen = _langGen; c.Uuid = p.Uuid; c.Name = p.Name; c.Muted = muted; c.Count = count; c.When = when;

        string name     = p.Name.Length > 0 ? p.Name : $"#{p.Uuid}";
        string whenText = when < 0 ? _loc.T("mt.bandmute.row.playing")
                        : when < 1000 ? _loc.TFormat("mt.bandmute.row.seconds", when)
                        : _loc.TFormat("mt.bandmute.row.minutes", when - 1000);
        string what     = _loc.TFormat(muted ? "mt.bandmute.row.muted" : "mt.bandmute.row.notes", count);
        c.Text = (muted ? "x " : "♪ ") + name + "   " + what + "   " + whenText;
        return c.Text;
    }

    private ColorRgba? MuteHeardColor(int slot)
    {
        var list = MuteHeard();
        int i = _muteHeardFirst + slot;
        if (i < 0 || i >= list.Count) return null;
        return _bandMuteEnabled && InstrumentMutePatch.IsMuted(list[i].Uuid)
            ? (ColorRgba?)_services.Theme.Colors.TextMuted
            : null;
    }

    // ── list 2: the rule set ──────────────────────────────────────────────────────────────────────────────────
    private HudElement[] BuildMutePickPool()
    {
        var pool = new HudElement[PickPoolSize];
        for (int s = 0; s < PickPoolSize; s++)
        {
            int slot = s;
            // The "✕" is a visual cue only — the whole row is the click target (removes the pick), as before.
            pool[s] = new SelectableElement(
                new RowElement(new HudElement[]
                {
                    new CellElement(new TextElement(() => MutePickLabel(slot), NoWrap: true), Weight: 1f),
                    new TextElement(() => MutePickLabel(slot).Length == 0 ? "" : "✕",
                        Color: () => MutedColor(), NoWrap: true),
                }, Gap: 6f),
                OnClick:  () => RemoveBandMutePick(_mutePickFirst + slot),
                Selected: () => false);   // this list IS the selection; highlighting every row would be noise
        }
        return pool;
    }

    private void RemoveBandMutePick(int idx)
    {
        if (idx < 0 || idx >= InstrumentMutePatch.Picks().Count) return;
        InstrumentMutePatch.RemovePickAt(idx);
        SaveBandMutePicks();
    }

    // Per pool slot, like the heard rows: rebuilt only when the pick, its name or the language changes.
    private readonly (long Uuid, string? Name, int Gen, string? Text)[] _mutePickRows =
        new (long, string?, int, string?)[PickPoolSize];

    private string MutePickLabel(int slot)
    {
        var picks = InstrumentMutePatch.Picks();
        int i = _mutePickFirst + slot;
        if (i < 0 || i >= picks.Count) return "";

        var pick = picks[i];
        ref var c = ref _mutePickRows[slot];
        if (c.Text != null && c.Gen == _langGen && c.Uuid == pick.Uuid && ReferenceEquals(c.Name, pick.Name)) return c.Text;
        string name = pick.Name.Length > 0 ? pick.Name : $"#{pick.Uuid}";
        // Flag entries that can't act yet: a name-only pick (uuid 0, from an older config) does nothing until that
        // player's name resolves, so it's worth showing rather than looking like an active rule.
        // No "− " prefix any more: the row's trailing ✕ is the remove cue.
        string text = pick.Uuid == 0 ? name + "  " + _loc.T("mt.bandmute.pick.waiting") : name;
        c = (pick.Uuid, pick.Name, _langGen, text);
        return text;
    }
}
