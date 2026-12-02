using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// UI for the Performance tool (was "Effect Filter"; effect state + rule: Plugin.EffectFilter.cs / EffectFilterPatch.cs;
// party list engine: Plugin.PartyThrottle.cs). Built to the approved prototype (option A, user-approved 2026-11-11).
// ToolHeader with the live status, then TWO COLUMNS:
//   left  — HIDE (seven On/Off rows, On = hidden: "Other players' effects" with three indented "…their" sub-rows, then
//           mine, boss & monster, telegraphs), exactly as the Effect Filter had it;
//   right — PARTY LIST ("Reduce party list updates" + an indented "Update rate" 5 / 10 per sec pair + a muted foot), WHERE
//           (Everywhere / Dungeons & raids — shared by BOTH features) and the muted effects footer.
// Every setting row = [label … control  ?]. Sub-rows dim while their parent toggle is off (they only refine it); WHERE
// dims while neither feature is on. The window id stays `multitool.effectfilter` so saved positions survive.
public sealed partial class Plugin
{
    private IWindowControl _effectWindow = null!;

    // Left column = the old 420 px window's content width (420 − 2 × 12 body padding), so the HIDE rows lay out exactly as
    // before: the in-game plain text is a fixed 14 px and "Telegraphs & important markers" must fit beside the 64 px chip
    // and the "?" without wrapping. Right column = room for the "Update rate" row: 16 indent + label + the two 28 px
    // pills + "?" (rule 18: widen, don't cram). Window = 12 + left + 8 + right + 12.
    private const float PerfLeftColW  = 396f;
    private const float PerfRightColW = 332f;
    private const float PerfColGap    = 8f;
    private const float EffWindowWidth = 24f + PerfLeftColW + PerfColGap + PerfRightColW;   // 760
    private const float EffRowHeight   = 28f;
    private const float EffSubIndent   = 16f;   // sub-row indent (the row Gap adds the usual 8 after it)

    private static byte[]? PerformanceIconPng() => CachedPng("icon-performance.png");

    private bool EffDim() => !EffAnyHide && !_ptOn;   // WHERE: neither feature is on
    private bool EffSubDim() => !_effOn;
    private bool PtSubDim() => !_ptOn;

    private HudElement BuildEffectFilterRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(PerformanceIconPng, "mt.tool.performance", PerformanceWindowStatus()),
        new RowElement(new HudElement[]
        {
            PerfColumn(PerfLeftColW, BuildEffHidePanel()),
            PerfColumn(PerfRightColW,
                BuildPartyListPanel(),
                SectionPanel(L("mt.perf.where"), L("mt.perf.where.hint"),
                    new RowElement(new HudElement[]
                    {
                        ChoicePill(L("mt.perf.everywhere"), () => _effEverywhere,  () => SetEffEverywhere(true),  EffDim),
                        ChoicePill(L("mt.perf.dungeons"),   () => !_effEverywhere, () => SetEffEverywhere(false), EffDim),
                    }, Gap: 6f)),
                new TextElement(L("mt.perf.foot"), Color: () => MutedColor())),
        }, Gap: PerfColGap),
    }, Gap: 8f);

    // A fixed-width column (Maestro Plugin.Settings.cs SettingsColumn): the always-true Fill Conditional is the one
    // element that reports flexibleHeight, so the Row grows both cells to the row height and the shorter column sits at
    // the TOP instead of being centred by the row's MiddleLeft alignment.
    private static HudElement PerfColumn(float width, params HudElement[] items) => new CellElement(
        new ConditionalElement(() => true, new ColumnElement(items, Gap: 8f), Fill: true),
        Width: width);

    // Rows are checked top to bottom in EffectFilterPatch.Rule, except telegraphs, which are checked FIRST: a marker
    // follows only its own row, whoever cast it.
    // Every row label doubles as its help popover's title; help bodies are mt.perf.help.* (all catalog keys).
    private HudElement BuildEffHidePanel() => SectionPanel(L("mt.perf.hide"), L("mt.perf.hide.hint"),
        EffRow("mt.perf.others",
            ToggleChip(() => _effOn, ToggleEffMaster),
            HelpDot("eff.others", "mt.perf.hide", "mt.perf.others", "mt.perf.help.others")),
        EffRow("mt.perf.pets",
            ToggleChip(() => _effPets, ToggleEffPets, EffSubDim),
            HelpDot("eff.pets", "mt.perf.hide", "mt.perf.pets", "mt.perf.help.pets"),
            EffSubDim),
        EffRow("mt.perf.buffs",
            ToggleChip(() => _effOthersBuffs, ToggleEffOthersBuffs, EffSubDim),
            HelpDot("eff.buff", "mt.perf.hide", "mt.perf.buffs", "mt.perf.help.buffs"),
            EffSubDim),
        EffRow("mt.perf.onMe",
            ToggleChip(() => _effOthersOnMe, ToggleEffOthersOnMe, EffSubDim),
            HelpDot("eff.onme", "mt.perf.hide", "mt.perf.onMe", "mt.perf.help.onMe"),
            EffSubDim),
        EffRow("mt.perf.mine",
            ToggleChip(() => _effHideMine, ToggleEffHideMine),
            HelpDot("eff.mine", "mt.perf.hide", "mt.perf.mine", "mt.perf.help.mine")),
        EffRow("mt.perf.monsters",
            ToggleChip(() => _effHideMonsters, ToggleEffHideMonsters),
            HelpDot("eff.monster", "mt.perf.hide", "mt.perf.monsters", "mt.perf.help.monsters")),
        EffRow("mt.perf.markers",
            // On hides boss warnings → the on chip uses the Caution (amber) look so the risk stays visible.
            ToggleChip(() => _effHideMarkers, ToggleEffHideMarkers, cautionOn: true),
            HelpDot("eff.markers", "mt.perf.hide", "mt.perf.markers", "mt.perf.help.markers")));

    // PARTY LIST: the toggle row, the indented rate sub-row (two segmented pills, dimmed while the toggle is off, like the
    // effect sub-rows) and a muted foot whose delay follows the chosen rate (same length either way → nothing moves).
    private HudElement BuildPartyListPanel() => SectionPanel(L("mt.perf.party"), L("mt.perf.party.hint"),
        EffRow("mt.perf.party.reduce",
            ToggleChip(() => _ptOn, TogglePartyThrottle),
            HelpDot("pt.reduce", "mt.perf.party", "mt.perf.party.reduce", "mt.perf.help.reduce")),
        EffRow("mt.perf.party.rate",
            new RowElement(new HudElement[]
            {
                ChoicePill(L("mt.perf.rate5"),  () => _ptRate == 5,  () => SetPartyRate(5),  PtSubDim),
                ChoicePill(L("mt.perf.rate10"), () => _ptRate != 5, () => SetPartyRate(10), PtSubDim),
            }, Gap: 6f),
            HelpDot("pt.rate", "mt.perf.party", "mt.perf.party.rate", "mt.perf.help.rate"),
            PtSubDim),
        new TextElement(() => _loc.T(_ptRate == 5 ? "mt.perf.party.foot5" : "mt.perf.party.foot10"),
            Color: () => MutedColor()));

    // [indent? | label (fills, ellipsizes) | control | ?], pinned to the prototype's 28 px row by the leading strut
    // (width 0 = a non-flexible height strut; a sub-row's strut is also its indent). Rows align MiddleLeft, so the 24 px
    // chip and "?" stay vertically centred. `dim` greys the label like its chip (a setting with no effect right now).
    // `labelKey` = a catalog key (live label).
    private HudElement EffRow(string labelKey, HudElement control, HudElement help, Func<bool>? dim = null) => new RowElement(
        new HudElement[]
        {
            new SpacerElement(dim != null ? EffSubIndent : 0f, EffRowHeight),
            new CellElement(new TextElement(L(labelKey), Color: () => Dimmed(TextColor(), dim), NoWrap: true)
                { Ellipsize = true }, Weight: 1f),
            control,
            help,
        }, Gap: 8f);

    // Window header + hub card status: ONE text source each (Plugin.EffectFilter.cs "status text"). Green only while a
    // feature is actually working (header) / switched on (hub card, like the other cards).
    private HudElement PerformanceWindowStatus() => new TextElement(PerfWindowStatusText,
        Color: () => EffFiltering || PtShowsActive ? StatusOn : MutedColor(), NoWrap: true);

    private HudElement PerformanceHubStatus() => new TextElement(PerfHubStatusText,
        Color: () => EffAnyHide || _ptOn ? StatusOn : MutedColor(), NoWrap: true);
}
