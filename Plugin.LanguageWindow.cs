using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// UI for the Language & Text tool: Language Unlock (mechanism: Plugin.Language.cs + LanguageUnlockPatch) and Instant
// Dialog (Plugin.InstantDialog.cs + InstantDialogPatch). House style (Plugin.Style.cs):
// header (icon + title + the hub card's live status chips), a muted description, then one panel per list with its
// toggle and a live status line. Both show lists are read once at boot, so a toggle can't act live; the status says
// "restart" until the game is restarted.
public sealed partial class Plugin
{
    private IWindowControl _languageWindow = null!;

    // Semantic (fixed) colours, like the Party/Social/Join chips: chips = text blue / voice violet / dialog amber; status
    // lines = ok green (StatusOn), info blue, error red, Caution amber (the SDK 2.28 theme has no Caution token, so the
    // fixed house Caution #ffcc73 — Stellar-Design-Language §3). "Off" text is MutedColor (theme-live).
    private static readonly ColorRgba ChipText    = Rgb(0x9cc8ff);
    private static readonly ColorRgba ChipVoice   = Rgb(0xb385ff);
    private static readonly ColorRgba ChipDialog  = Rgb(0xffcc73);
    private static readonly ColorRgba ChipCaution = Rgb(0xffcc73);
    private static readonly ColorRgba LangInfo   = Rgb(0x9cc8ff);
    private static readonly ColorRgba LangErr    = Rgb(0xff4d4f);

    private static byte[]? LanguageIconPng() => CachedPng("icon-language.png");

    private bool LangRestartPending => _langUnlock != _langUnlockAtBoot || _voiceUnlock != _voiceUnlockAtBoot;

    private HudElement BuildLanguageRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(LanguageIconPng, "mt.tool.language", LanguageStatus()),
        new TextElement(L("mt.lang.desc"), Color: () => (ColorRgba?)MutedColor()),

        // The two unlocks only apply at the next game start; the dialog setting applies live — each panel's hint says which.
        SectionPanel(L("mt.lang.text"), L("mt.lang.afterRestart"),
            // Same toggle-row builder as Auto-Accept (Plugin.InviteAccept.cs), so the rows line up across tools.
            InviteToggleRow("mt.lang.text.toggle", () => _langUnlock, OnLangUnlockToggle),
            new TextElement(() => TextLangStatus().Text, Color: () => (ColorRgba?)TextLangStatus().Color)),

        SectionPanel(L("mt.lang.voice"), L("mt.lang.afterRestart"),
            InviteToggleRow("mt.lang.voice.toggle", () => _voiceUnlock, OnVoiceUnlockToggle),
            new TextElement(() => VoiceLangStatus().Text, Color: () => (ColorRgba?)VoiceLangStatus().Color)),

        // Instant Dialog (Plugin.InstantDialog.cs). The toggle stays clickable when unavailable (the setting is kept for
        // a future build that hooks again); only the line below turns into the Caution warning.
        SectionPanel(L("mt.lang.dialog"), L("mt.lang.appliesNow"),
            InviteToggleRow("mt.lang.dialog.toggle", () => _instantDialog, OnInstantDialogToggle),
            new TextElement(() => _loc.T(InstantDialogPatch.Available ? "mt.lang.dialog.on" : "mt.lang.dialog.unavailable"),
                Color: () => (ColorRgba?)(InstantDialogPatch.Available ? MutedColor() : ChipCaution))),
    }, Gap: 8f);

    // Live status, shared by the hub card and this window's header (one builder → they can't drift): a chip per list,
    // lit when that unlock actually added languages THIS session, then the count or a restart hint.
    private HudElement LanguageStatus() => new RowElement(new HudElement[]
    {
        StatusChip(L("mt.lang.chip.text"),  ChipText,  () => _langUnlockAtBoot  && LanguageUnlockPatch.State      == LanguageUnlockPatch.Outcome.Added),
        StatusChip(L("mt.lang.chip.voice"), ChipVoice, () => _voiceUnlockAtBoot && LanguageUnlockPatch.VoiceState == LanguageUnlockPatch.Outcome.Added),
        // Lit only when the setting is on AND the patch actually hooked the game (live — no restart involved).
        StatusChip(L("mt.lang.chip.dialog"), ChipDialog, () => _instantDialog && InstantDialogPatch.Available),
        new TextElement(LanguageStatusTail, Color: () => MutedColor(), NoWrap: true),
    }, Gap: 4f);

    // The count-bearing lines are composed once per (count, language): the Funcs are polled every refresh.
    private LocByInt? _langTailCount, _langTextAdded, _langVoiceAdded;

    private string LanguageStatusTail()
    {
        if (LangRestartPending) return _loc.T("mt.lang.tail.restart");
        // Shown = the game's final show list (native ∪ ours, lang_exclude already applied) — the real Settings count.
        if (_langUnlockAtBoot && LanguageUnlockPatch.State == LanguageUnlockPatch.Outcome.Added)
            return (_langTailCount ??= new LocByInt(n => _loc.TFormat("mt.lang.tail.count", n)))
                .Get(_langGen, LanguageUnlockPatch.Shown.Length);
        return "";
    }

    private (string Text, ColorRgba Color) TextLangStatus()
    {
        if (_langUnlock != _langUnlockAtBoot) return (_loc.T("mt.lang.restartNeeded"), LangInfo);
        if (!_langUnlockAtBoot)               return (_loc.T("mt.lang.text.off"), MutedColor());
        return LanguageUnlockPatch.State switch
        {
            LanguageUnlockPatch.Outcome.Added        => ((_langTextAdded ??= new LocByInt(n => _loc.TFormat("mt.lang.text.added", n)))
                                                            .Get(_langGen, LanguageUnlockPatch.Shown.Length), StatusOn),
            LanguageUnlockPatch.Outcome.NothingToAdd => (_loc.T("mt.lang.text.nothing"), LangInfo),
            LanguageUnlockPatch.Outcome.NoData       => (_loc.T("mt.lang.text.noData"), LangErr),
            // CheckFailed, and Unknown (patch install failed / show list never read). Detail is in our log.
            _                                        => (_loc.T("mt.lang.text.failed"), LangErr),
        };
    }

    private (string Text, ColorRgba Color) VoiceLangStatus()
    {
        if (_voiceUnlock != _voiceUnlockAtBoot) return (_loc.T("mt.lang.restartNeeded"), LangInfo);
        if (!_voiceUnlockAtBoot)                return (_loc.T("mt.lang.voice.off"), MutedColor());
        return LanguageUnlockPatch.VoiceState switch
        {
            // The voice names are the game's own (left as the client spells them); the list is fixed for the session.
            LanguageUnlockPatch.Outcome.Added        => ((_langVoiceAdded ??= new LocByInt(_ =>
                                                            _loc.TFormat("mt.lang.voice.added", string.Join(", ", LanguageUnlockPatch.VoiceUnlockedNames))))
                                                            .Get(_langGen, LanguageUnlockPatch.VoiceUnlockedNames.Length), StatusOn),
            LanguageUnlockPatch.Outcome.NothingToAdd => (_loc.T("mt.lang.voice.nothing"), LangInfo),
            _                                        => (_loc.T("mt.lang.voice.failed"), LangErr),
        };
    }

    // One save per click (MultiTool-Plugin.md §4.1).
    private void OnLangUnlockToggle(bool on)
    {
        _langUnlock = on;
        _cfg.Set<bool>("lang_unlock", on);
        _cfg.Save();
    }

    private void OnVoiceUnlockToggle(bool on)
    {
        _voiceUnlock = on;
        _cfg.Set<bool>("voice_unlock_enabled", on);
        _cfg.Save();
    }
}
