using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// UI for the Dungeon tool (mechanisms: Plugin.Dungeon.cs and its partials). Built to the approved prototype
// _scratch\prototypes\multitool-dungeon.html (+ the credit footer, option A of multitool-dungeon-credit.html, + the
// Auto-leave lock of multitool-dungeon-autoleave-lock.html):
// a "Dungeon" hub card (last) + this window = ToolHeader (icon, title, live "N on" / "All off"), three SectionPanels —
// RESULT SCREEN (description, the "Show Leave button immediately" switch, then INDENTED under it: the "Auto leave
// dungeon" sub-switch — disabled and dimmed while Show Leave is off, its saved value kept — the "Leave after: N s" slider
// row enabled only while Auto leave is effective (Show Leave AND Auto leave), and its muted range note), START COUNTDOWN (description, one switch), CUTSCENES (description, one switch, the indented "Show cutscene
// countdown on HUD" sub-switch — disabled and dimmed while Skip cutscenes is off — and its indented muted note) — then a
// full-width Neutral "Close" and the muted, centred "Contributed by EGYN" line. The window auto-sizes (height 0).
public sealed partial class Plugin
{
    private const float DgDelayLabelW = 120f;   // "Leave after: 10 s" + translations; ellipsizes beyond
    private const float DgSubIndent   = 16f;    // sub-row indent (the row Gap adds 6 more → 22 px, like the prototype)
    private const string DgCreditName = "EGYN"; // never translated (approved credit wording)

    private HudElement BuildDungeonRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(DungeonIconPng, "mt.tool.dungeon", DungeonStatus()),
        SectionPanel(L("mt.dungeon.result"), null,
            new TextElement(L("mt.dungeon.result.desc"), Color: () => MutedColor()),
            InviteToggleRow("mt.dungeon.result.instant", () => _instantLeave, ApplyInstantLeave),
            // Auto leave = a sub-switch of Show Leave (same pattern as the cutscene HUD sub-switch below). The toggle
            // shows the SAVED value; what runs is AutoLeaveOn (Plugin.DungeonLeave.cs).
            new RowElement(new HudElement[]
            {
                new SpacerElement(DgSubIndent, 0f),
                new ToggleElement(Label: () => "", Get: () => _autoLeave, Set: ApplyAutoLeave,
                    Enabled: () => _instantLeave),
                new TextElement(L("mt.dungeon.result.auto"), Color: () => Dimmed(TextColor(), DgAutoSubDim)),
            }, Gap: 6f),
            new RowElement(new HudElement[]
            {
                new SpacerElement(DgSubIndent, 0f),
                new CellElement(new TextElement(DgDelayText, Color: () => Dimmed(TextColor(), DgDelayDim), NoWrap: true)
                    { Ellipsize = true }, Width: DgDelayLabelW),
                // Flexible cell so the slider takes the leftover width (fixed cells alone collapse it to a pill).
                new CellElement(new SliderElement(
                    Get: () => _autoLeaveDelaySec,
                    Set: ApplyAutoLeaveDelay,
                    Min: 0f, Max: 10f,
                    Enabled: () => AutoLeaveOn), Weight: 1f),
            }, Gap: 6f),
            new RowElement(new HudElement[]
            {
                new SpacerElement(DgSubIndent, 0f),
                // Weighted cell so the note wraps inside the indented width instead of widening the window.
                new CellElement(new TextElement(L("mt.dungeon.result.delayNote"),
                    Color: () => Dimmed(MutedColor(), DgDelayDim)), Weight: 1f),
            }, Gap: 6f)),
        SectionPanel(L("mt.dungeon.start"), null,
            new TextElement(L("mt.dungeon.start.desc"), Color: () => MutedColor()),
            InviteToggleRow("mt.dungeon.start.toggle", () => _startSkip, ApplyStartSkip)),
        SectionPanel(L("mt.dungeon.cutscene"), null,
            new TextElement(L("mt.dungeon.cutscene.desc"), Color: () => MutedColor()),
            InviteToggleRow("mt.dungeon.cutscene.toggle", () => _cutsceneDisable, SetCutsceneDisable),
            new RowElement(new HudElement[]
            {
                new SpacerElement(DgSubIndent, 0f),
                new ToggleElement(Label: () => "", Get: () => _cutHudOn, Set: SetCutsceneHud,
                    Enabled: () => _cutsceneDisable),
                new TextElement(L("mt.dungeon.cutscene.hud"), Color: () => Dimmed(TextColor(), DgCutSubDim)),
            }, Gap: 6f),
            new RowElement(new HudElement[]
            {
                new SpacerElement(DgSubIndent, 0f),
                // Weighted cell so the note wraps inside the indented width instead of widening the window.
                new CellElement(new TextElement(L("mt.dungeon.cutscene.hudNote"),
                    Color: () => Dimmed(MutedColor(), DgCutSubDim)), Weight: 1f),
            }, Gap: 6f)),
        NeutralButton(L("mt.common.close"), () => _dungeonWindow.SetVisible(false)),
        // Credit footer (approved option A). ONE rich text so the name can sit anywhere a translation puts it: the
        // sentence is muted (element colour), the name is bold in the brighter body colour via a TMP <color> tag
        // (RichEmoji = the TMP path with rich text on; Dungeon-Access-Hub.md uses the same trick).
        new RowElement(new HudElement[]
        {
            new TextElement(DgCreditText, Color: () => MutedColor(), NoWrap: true) { RichEmoji = true },
        }, Justify: RowJustify.Center),
    }, Gap: 8f);

    private bool DgAutoSubDim() => !_instantLeave;
    private bool DgDelayDim() => !AutoLeaveOn;
    private bool DgCutSubDim() => !_cutsceneDisable;

    // "Leave after: N s", rebuilt only when the delay or the language changes.
    private LocByInt? _dgDelayText;
    private string DgDelayText() =>
        (_dgDelayText ??= new LocByInt(k => _loc.TFormat("mt.dungeon.result.delay", k))).Get(_langGen, _autoLeaveDelaySec);

    // "Contributed by <b><color=#rrggbb>EGYN</color></b>", rebuilt only when the language or the body colour (theme)
    // changes. The colour is packed to 24-bit so the compare is one int.
    private LocByInt? _dgCreditText;
    private int _dgCreditRgb = -1;
    private string DgCreditText()
    {
        var c = TextColor();
        int rgb = (Byte8(c.R) << 16) | (Byte8(c.G) << 8) | Byte8(c.B);
        if (rgb != _dgCreditRgb) { _dgCreditRgb = rgb; _dgCreditText = null; }
        return (_dgCreditText ??= new LocByInt(k => _loc.TFormat("mt.dungeon.credit",
            "<b><color=#" + k.ToString("x6") + ">" + DgCreditName + "</color></b>"))).Get(_langGen, rgb);
    }

    private static int Byte8(float v) => (int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);
}
