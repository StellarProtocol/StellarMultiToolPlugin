using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.MultiTool;

// The hub window (multitool.hub): the banner, then one card per tool (approved mockup multitool-hub.html option C).
// Each card = [40px icon] | [bold title over the tool's live status line] | › and opens that tool's window centred on
// the hub. Adding a tool = one entry in BuildHubTools().
//
// Z-order: opened via WindowCenterer.OpenCentred, which ALWAYS fronts — a once-fronted window permanently outranks
// never-fronted ones (ZFront sorts before ZSeq and survives hide), so every MultiTool open fronts.
public sealed partial class Plugin
{
    private IWindowControl _hubWindow = null!;

    private sealed class HubTool
    {
        public Func<string>         Title    = () => "";   // live catalog label (L(key))
        public Func<byte[]?>        Icon     = () => null;
        public Func<HudElement>     Status   = null!;   // the same builder the tool window's header uses
        public Func<string>?        TitleTail;          // muted text right after the bold title ("· 16"), or null
        public IWindowControl       Window   = null!;
        public WindowCenterer       Centerer = null!;   // re-centres Window on the hub's current centre (WindowCenterer.cs)
    }

    private readonly List<HubTool> _hubTools = new();

    // More cards than this → the card column scrolls at a fixed height that fits exactly this many cards. 7 = every
    // release card (Dungeon made it 7), so the release hub never scrolls; it grows with its content.
    private const int   HubMaxVisibleCards = 7;
    // Card pitch, PINNED for every card: a HubCardStrut-tall spacer in the card row (rows align MiddleLeft, so the icon
    // and text stay vertically centred) + the SelectableElement's 4px vertical padding each side = 56. Pinned because the
    // cards differ naturally (in-game: Mute 48px vs Auto-Accept 56px — the chip row is taller than plain status text),
    // which cut the 5th card of the fixed-height scroll in half.
    private const float HubCardStrut  = 48f;
    private const float HubCardHeight = HubCardStrut + 8f;
    private const float HubCardGap    = 8f;

#if DEBUG
    // Debug builds repeat the card list so the >6-card scroll path can be seen (6 tools → 18 cards).
    // Release builds never duplicate.
    private const int HubDebugCardCopies = 3;
#else
    private const int HubDebugCardCopies = 1;
#endif

    private void BuildHubTools()
    {
        AddHubTool("mt.tool.bandmute",    BandMuteIconPng,   BandMuteStatus,   _bandMuteWindow);
        AddHubTool("mt.tool.autoaccept",  AutoAcceptIconPng, InviteStatusCompact, _inviteWindow, InviteStatusTailCompact);
        AddHubTool("mt.tool.language",    LanguageIconPng,   LanguageStatus,   _languageWindow);
        AddHubTool("mt.tool.performance", PerformanceIconPng, PerformanceHubStatus, _effectWindow);
        AddHubTool("mt.tool.powersave",   PowerSaveIconPng,  PowerSaveStatus,  _powerSaveWindow);
        AddHubTool("mt.tool.gameui",      GameUiIconPng, GameUiStatus,     _rewardPopupWindow);
        AddHubTool("mt.tool.dungeon",     DungeonIconPng,    DungeonStatus,    _dungeonWindow);
    }

    private void AddHubTool(string titleKey, Func<byte[]?> icon, Func<HudElement> status, IWindowControl window,
                            Func<string>? titleTail = null) =>
        _hubTools.Add(new HubTool
        {
            Title = L(titleKey), Icon = icon, Status = status, Window = window, TitleTail = titleTail,
            Centerer = new WindowCenterer(_services.Framework, window, HubWindowCentre),
        });

    private void DisposeHub()
    {
        foreach (var t in _hubTools) t.Centerer.Stop();
    }

    // Centre of the hub's CURRENT rect (canvas units, same space as SetRect), or null while it isn't laid out so the
    // centerer keeps trying. Clamping to the canvas is WindowCenterer's job. Same shape as InviteMainWindowCentre.
    private (float X, float Y)? HubWindowCentre(float cw, float ch)
    {
        if (!_hubWindow.IsShown) return null;
        var h = _hubWindow.Rect;
        if (h.Width <= 1f || h.Height <= 1f) return null;
        return (h.X + h.Width / 2f, h.Y + h.Height / 2f);
    }

    // Every click re-centres, including when the tool window is already open (Begin restarts the bounded settle).
    private static void OpenHubTool(HubTool t)
    {
        t.Centerer.OpenCentred();   // fronts it only if already open (WindowCenterer.OpenCentred)
    }

    private HudElement BuildHubRoot()
    {
        BuildHubTools();

        var cards = new List<HudElement>();
        for (int copy = 0; copy < HubDebugCardCopies; copy++)
            foreach (var t in _hubTools) cards.Add(HubCard(t));

        HudElement cardColumn = new ColumnElement(cards, Gap: HubCardGap);
        if (cards.Count > HubMaxVisibleCards)
            cardColumn = new ScrollElement(cardColumn,
                Height: HubMaxVisibleCards * HubCardHeight + (HubMaxVisibleCards - 1) * HubCardGap)
            { FixedHeight = true };

        return new ColumnElement(new HudElement[]
        {
            // Banner art (832x128 drawn at 416x64; the "MultiTool / Small quality-of-life tools" text is baked in).
            new RowElement(new HudElement[] { new ImageElement(BannerPng, 416, 64) }, Justify: RowJustify.Center),
            cardColumn,
        }, Gap: 10f);
    }

    // A raised card (CardColor, not the panel-based Tile: it sits directly on the window, where Tile blended in; faded
    // with the window opacity). Bubble fill, sitting directly in the Column → full width, around a SelectableElement row, so the
    // selectable's default hover wash covers the whole card. Bubble OUTSIDE the selectable on purpose: a bubble wrapped
    // IN a selectable gets a full-width chip painted behind it (WindowBuilder-Patterns.md §BubbleElement).
    //
    // The › is ALWAYS visible (every card, every language): the icon, chevron and margin are fixed-width, so the weighted
    // text Cell is the only thing that gives way — it fills the space between them (it replaces the old flexible spacer)
    // and the title / status text ellipsize inside it. A long translated status (ja / fil Performance) ran under the ›.
    // Text statuses get Ellipsize here; a chip-row status (Auto-Accept, Language) is fixed-width pills and can't shrink.
    private const float HubChevronW = 10f;   // > the bold-18 "›" glyph; right-aligned, so the glyph sits where it always did

    private HudElement HubCard(HubTool t)
    {
        var status = t.Status();
        if (status is TextElement s) status = s with { Ellipsize = true };   // the tool window's header keeps its own
        return new BubbleElement(new SelectableElement(
            new RowElement(new HudElement[]
            {
                IconBox(t.Icon, ToolIconSize),
                new CellElement(new ColumnElement(new HudElement[]
                {
                    HubCardTitle(t),
                    status,
                }, Gap: 2f), Weight: 1f),
                // Bold (styled/TMP path) so FontSize applies, and a glyph missing from the plain menu font can't fall back
                // to a taller OS font and grow the row. Fixed-width cell → the text cell can never squeeze it.
                new CellElement(new TextElement(() => "›", Color: () => MutedColor(), Align: TextAlign.Right, NoWrap: true,
                    FontSize: 18) { Bold = true }, Width: HubChevronW),
                new SpacerElement(2f, HubCardStrut),   // right margin + the height strut that pins every card to HubCardHeight
            }, Gap: 10f),
            OnClick: () => OpenHubTool(t)))
        {
            FillColorFn = () => Fade(CardColor()), PaddingX = 0f, PaddingY = 0f,
        };
    }

    // The bold title, or (a card with a TitleTail: Auto-Accept's "· 16", approved design A) title + muted tail on one
    // line, the tail right after the title. The Row sits in the weighted text cell's Column (force-expand width = the
    // cell width), so a long title still ellipsizes before the ›. Only the title may give way: every Text has minWidth 0
    // and a squeezed Row shrinks its children proportionally (WindowBuilder-Patterns.md "fill-and-ellipsize"), which
    // would cut the count too — so the tail sits in a transparent, unpadded Bubble, whose width solver pins
    // min = preferred = its natural width (bubbles never shrink). Not FillEllipsized: a weighted title cell would push
    // the count to the card's right edge instead of beside the title.
    private static readonly ColorRgba HubClear = new(0f, 0f, 0f, 0f);
    private const float HubTitleTailMaxWidth = 150f;   // explicit cap (a MaxWidth-0 bubble caps at its parent's width)

    private HudElement HubCardTitle(HubTool t)
    {
        var title = new TextElement(t.Title, Color: () => TextColor(), Emphasis: true, NoWrap: true) { Ellipsize = true };
        if (t.TitleTail == null) return title;
        return new RowElement(new HudElement[]
        {
            title,
            new BubbleElement(new TextElement(t.TitleTail, Color: () => MutedColor(), NoWrap: true))
                { FillColor = HubClear, PaddingX = 0f, PaddingY = 0f, MaxWidth = HubTitleTailMaxWidth },
        }, Gap: 4f);
    }
}
