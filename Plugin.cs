using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Plugins;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// MultiTool — a hub of small, self-contained tools that don't each warrant their own plugin. A single "MultiTool"
// launcher tile opens a hub window whose buttons each open one sub-menu window per tool.
//
// Currently:
//   • Band Mute — mute specific other players' band instruments.
//   • Auto-Accept Invites — auto-accept party invites / join requests / social invites (whitelist-only); one Players
//     roster with per-person Party/Social switches; "Clear all" asks for confirmation.
//   • Profile-card "Auto-Accept" button — opens a per-player dialog with that person's Party / Social switches.
//   • Language Unlock — show every text language (and extra voice languages) this client ships in the game's own
//     Settings > Language; applies from the next game start (moved from MahiruUtility, settings imported once).
//   • Performance (was Effect Filter) — skip loading chosen skill effects (other players', mine, monsters, telegraphs — every switch
//     means hide) for FPS in crowded fights (EffectFilterPatch.cs), and throttle the party list's HP/buff redraws
//     (Plugin.PartyThrottle.cs).
//   • Power Saving — the game's mobile AFK screensaver on PC: hotkey (default End) or the window's "Enter power saving"
//     pill; a native Exit button leaves it (Plugin.PowerSave.cs, moved from MahiruUtility 2026-11-15).
//   • Auto-close reward popup — closes the daily monthly-card popup after sending its "seen" ack, so it stops
//     re-showing every login (Plugin.RewardPopup.cs). Logic only for now (default off, no hub card yet).
//   • Dungeon — the result screen's Leave button at once / auto leave, skip the start countdown screen, skip cutscenes
//     (+ small HUD countdown cards). Contributed by EGYN; ported from Experiment (Plugin.Dungeon.cs).
//
// Adding a tool:
//   1. Put it in its own partial `Plugin.<Feature>.cs` with an `Init<Feature>()` that registers its window via
//      RegisterWindow(...) (and a `Dispose<Feature>()` if it owns patches/hotkeys beyond the window).
//   2. Call `Init<Feature>()` from the constructor (and `Dispose<Feature>()` from Dispose).
//   3. Add ONE entry for it to BuildHubTools (Plugin.Hub.cs) — title, icon, status builder, window.
public sealed partial class Plugin : IStellarPlugin
{
    public string Name => "MultiTool";

    private readonly IPluginServices _services;
    private readonly IConfigSection  _cfg;
    private bool _cfgLoadDirty;   // an Init* staged a config migration; saved once at the end of the constructor
    private readonly List<IWindowControl> _windows   = new();
    private readonly List<IDisposable>    _launchers = new();

    public Plugin(IPluginServices services)
    {
        _services = services;
        _cfg = _services.Config.GetSection("settings");
        // Before every Init*: they build windows whose labels and titles read _loc (Plugin.Loc.cs).
        InitLocalization();

        // Sub-menus are registered as hidden windows with NO launcher tile of their own —
        // they are opened from the single hub window below.
        // Language Unlock first: its patch must be in place when the game boots its language list (and its one-time
        // Mahiru settings import must be staged before the single save below) (Plugin.Language.cs).
        InitLanguageUnlock();
        InitBandMute();      // Band Mute: silence specific other players' band instruments (Plugin.BandMute.cs)
        InitInviteAccept();   // Auto-Accept Invites: party + interaction invite auto-accept (Plugin.InviteAccept.cs)
        InitProfileCardAdd(); // "Auto-Accept" on the native profile card → per-player dialog — needs the lists (Plugin.ProfileCardAdd.cs)
        InitPartyThrottle();  // Performance → party list throttle; state only, its 1 Hz tick waits for the world (Plugin.PartyThrottle.cs)
        InitEffectFilter();   // Performance window + effect filter: skip loading chosen skill effects (Plugin.EffectFilter.cs)
        InitPowerSave();      // Power Saving: screensaver hotkey + window (Plugin.PowerSave.cs)
        InitRewardPopup();    // Auto-close the daily monthly-card popup (+ seen-ack); + Game UI window (Plugin.RewardPopup.cs)
        InitWardrobeMerge();  // Game UI: Wardrobe clothes + accessory slots side by side (Plugin.WardrobeMerge.cs)
        InitDungeon();        // Dungeon: leave options, start countdown skip, cutscene skip + HUD cards (Plugin.Dungeon.cs)

        // Load-time migrations above only STAGE (Set) and raise _cfgLoadDirty; persist them with ONE save here. Each
        // Init saving on its own meant back-to-back writes, and the framework's single-thread writer has no retry on
        // IOException — the second could hit a transient lock on the just-written file and be dropped.
        if (_cfgLoadDirty) { _cfg.Save(); _cfgLoadDirty = false; }

        // The one and only main-menu tile — opens the hub, which links out to the sub-menus (Plugin.Hub.cs).
        _hubWindow = RegisterWindow("multitool.hub", "mt.launcher.title", 0, BuildHubRoot());
        _launchers.Add(_services.Launcher.Register(new LauncherEntry(
            // Title stays the stable English identity (pinning keys on it); TitleProvider is the live-localized display.
            Title:   "MultiTool",
            IconPng: LoadIconPng(),
            IconKey: null,
            // Show + front (no centring): a once-fronted tool window permanently outranks never-fronted ones, so every
            // MultiTool open fronts — see WindowCenterer.OpenCentred (user-approved Rule 5 exception).
            OnOpen:  () => { _hubWindow.SetVisible(true); _hubWindow.BringToFront(); })
        { Group = LauncherGroup.Plugin,
          TitleProvider = () => _loc.T("mt.launcher.title"),
          // Gate the MultiTool launcher tile to the in-world phase.
          ShouldShow = () => _services.ClientState.Phase == GamePhase.World }));

        _services.ClientState.Logout += OnLogoutHideWindows;

        _services.Log.Info("[MultiTool] constructed");
    }

    // Logout → close every MultiTool window, so none lingers through the logout transition (the phase stays World until
    // the login view appears, so ShouldRender alone keeps them up meanwhile) and none pops back open at the next login
    // (Visible would otherwise survive). SYNCHRONOUS on purpose: Update is world-gated, so an IFramework.Post from here
    // would only run at the next login (Game-Phases-and-Tick-Gating.md §4). Raised once on the main thread.
    private void OnLogoutHideWindows() => HideAllWindows();

    // Hide every MultiTool window and stop any centre-settle. Also used by Power Saving's "Enter power saving".
    private void HideAllWindows()
    {
        foreach (var w in _windows)
            try { w.SetVisible(false); } catch { }
        // Stop any centre-settle still ticking (it would otherwise resume at the next login).
        try { DisposeHub(); } catch { }
        try { _invAddCenter?.Stop(); } catch { }
        try { _invCardCenter?.Stop(); } catch { }
        try { _invClearCenter?.Stop(); } catch { }
    }

    // Registers a hidden, draggable menu window (no launcher tile). Windows are staggered so they don't stack.
    // DefaultRect is a fixed literal (calibrated to the 2560×1440 reference canvas), NOT derived from ScreenWidth:
    // "reset all HUD" restores it from a path where ScreenWidth reads 0 → a ScreenWidth-relative x lands off-screen
    // (WindowBuilder-Patterns.md §"DefaultRect must be a CONSTANT").
    // `width` defaults to 440 (every existing menu); a wider window is shifted left so it stays on the 2560 canvas
    // (x = min(2100, 2540 − width) — still a constant per window, never ScreenWidth-derived). Non-resizable windows take
    // their width from DefaultRect at build time; a saved layout only restores the POSITION (WindowRenderer.SetRect
    // writes sizeDelta only when Resizable), so a changed default width applies even with an old saved layout.
    // `titleKey` is a catalog key: Title is captured once, TitleProvider re-localizes the chrome on a language switch.
    private IWindowControl RegisterWindow(string id, string titleKey, int index, HudElement root, float width = 440f)
    {
        IWindowControl w = null!;
        w = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(
                Id:          id,
                Title:       _loc.T(titleKey),
                DefaultRect: new WindowRect(MathF.Min(2100f, 2540f - width), 20f + index * 40f, width, 0f),
                Category:    WindowCategory.Tools,
                Style:       WindowPanelStyle.GlassMenu)
            { Draggable = true, Closable = true, StartVisible = false,
              TitleProvider = () => _loc.T(titleKey),
              // In-world only, and hidden during loading screens (Game-Phases-and-Tick-Gating.md §5). Every MultiTool
              // tool is an in-world tool; showing at title/menus left open windows over the login screen after logout.
              // The phase stays World until the login view appears (§4), so logout ALSO hides them (OnLogoutHideWindows).
              ShouldRender = () => _services.ClientState.Phase == GamePhase.World
                                && (_services.ClientState.UiState & GameUIState.Loading) == 0 },
            Root: root,
            OnClose: () => w!.SetVisible(false)));
        _windows.Add(w);
        return w;
    }

    private static byte[]? LoadIconPng() => CachedPng("multitool-icon.png");   // Plugin.Style.cs

    public void Dispose()
    {
        try { _services.ClientState.Logout -= OnLogoutHideWindows; } catch { }
        DisposeHub();
        DisposeBandMute();
        DisposeProfileCardAdd();
        DisposeInviteCardDialog();
        DisposeInviteClearConfirm();
        DisposeInviteAddDialog();
        DisposeInviteAccept();
        DisposeLanguageUnlock();
        DisposePartyThrottle();
        DisposeEffectFilter();
        DisposePowerSave();   // exits an active session first: never leave the player throttled / logo-covered
        DisposeRewardPopup();
        DisposeWardrobeMerge();
        DisposeDungeon();     // flags off (wrappers pass through), retry/polls stopped, a pending delay save flushed
        DisposeLocalization();
        foreach (var l in _launchers) l.Dispose();
        foreach (var w in _windows) w.Remove();
    }
}
