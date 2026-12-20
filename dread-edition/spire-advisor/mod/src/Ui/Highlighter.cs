using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rewards;
using SpireAdvisor.Convenience;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;

namespace SpireAdvisor.Ui;

/// <summary>A game UI node that belongs to an action, and what part of the action it is.</summary>
public struct UiTarget
{
    public Control Node;

    /// <summary>0 = what you click (card, button, map node), 1 = the target of a card / potion, 2 = auxiliary tool switch.</summary>
    public int Role;

    /// <summary>Optional multi-node footprint (e.g. Crystal Sphere 3x3 Big tool bounding box across neighbor cells).</summary>
    public Control[]? GroupNodes;

    /// <summary>Optional custom frame &amp; badge highlight color (e.g. Cyan for Crystal 1x1 Small vs Gold for 3x3 Big).</summary>
    public Color? CustomColor;

    /// <summary>Optional badge prefix/label override (e.g. "3x3" or "1x1" for Crystal Sphere).</summary>
    public string? BadgeTag;

    /// <summary>True when targeting a card node (hand fan, card select, card reward) for tailored rounded/rotated framing.</summary>
    public bool IsCard;
}

/// <summary>
/// Finds the game's own UI nodes for a legal action (read only: nodes are looked up, never changed). The same lookups the
/// assist uses to click; here they only tell the highlighter where to draw.
/// </summary>
public static class UiLocator
{
    public static void Find(DecisionKind kind, LegalAction a, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? selection, List<UiTarget> into)
    {
        into.Clear();
        IOverlayScreen? top = NOverlayStack.Instance?.Peek();
        Node? topNode = top as Node;
        bool topValid = topNode != null && GodotObject.IsInstanceValid(topNode);
        switch (a.Verb)
        {
            case Verb.PlayCard:
                Add(into, HandHolder(a.Source.Card), 0, isCard: true);
                Add(into, CreatureNode(a.Target), 1);
                return;
            case Verb.UsePotion:
            case Verb.DiscardPotion:
            {
                NRun? nrun = NRun.Instance;
                IReadOnlyList<MegaCrit.Sts2.Core.Nodes.Potions.NPotionHolder>? holders =
                    nrun != null && GodotObject.IsInstanceValid(nrun) ? nrun.GlobalUi?.TopBar?.PotionContainer?.Holders : null;
                if (holders != null && a.Source.Index >= 0 && a.Source.Index < holders.Count)
                {
                    Add(into, holders[a.Source.Index], 0);
                }
                Add(into, CreatureNode(a.Target), 1);
                return;
            }
            case Verb.EndTurn:
            {
                NCombatRoom? combatRoom = NCombatRoom.Instance;
                Add(into, combatRoom != null && GodotObject.IsInstanceValid(combatRoom) ? combatRoom.Ui?.EndTurnButton : null, 0);
                return;
            }
            case Verb.Travel:
            {
                NMapScreen? map = NMapScreen.Instance;
                MapPoint mp = a.Source.MapPoint;
                Add(into, map != null && GodotObject.IsInstanceValid(map) ? Assist.FindAll<NMapPoint>(map).FirstOrDefault(p => GodotObject.IsInstanceValid(p) && p.Point == mp) : null, 0);
                return;
            }
        }
        switch (kind)
        {
            case DecisionKind.Confirm:
            {
                if (NModalContainer.Instance?.OpenModal is NAbandonRunConfirmPopup popup
                    && GodotObject.IsInstanceValid(popup)
                    && popup._verticalPopup is NVerticalPopup vp
                    && GodotObject.IsInstanceValid(vp))
                {
                    Add(into, a.Source.Index == 1 ? vp.YesButton : vp.NoButton, 0);
                }
                return;
            }
            case DecisionKind.Reward when topValid && top is NRewardsScreen rs:
                Add(into, a.Verb == Verb.Proceed ? rs._proceedButton : Assist.FindAll<NRewardButton>(rs).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && b.Reward == a.Source.Reward), 0);
                return;
            case DecisionKind.CardReward when topValid && top is NCardRewardSelectionScreen cr:
                if (a.Verb == Verb.PickOfferCard)
                {
                    Add(into, cr._cardRow != null && GodotObject.IsInstanceValid(cr._cardRow)
                        ? Assist.FindAll<NCardHolder>(cr._cardRow).FirstOrDefault(h => GodotObject.IsInstanceValid(h) && !h.IsQueuedForDeletion() && h.CardModel == a.Source.Card)?.Hitbox
                        : null, 0, isCard: true);
                }
                else
                {
                    int k = IndexOf(cr._extraOptions, a.Source.Object);
                    if (cr._rewardAlternativesContainer != null && GodotObject.IsInstanceValid(cr._rewardAlternativesContainer))
                    {
                        List<NCardRewardAlternativeButton> alts = Assist.FindAll<NCardRewardAlternativeButton>(cr._rewardAlternativesContainer).Where(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion()).ToList();
                        Add(into, k >= 0 && k < alts.Count ? alts[k] : null, 0);
                    }
                }
                return;
            case DecisionKind.CardSelect:
                CardSelect(a, selKind, picked, selection, topValid ? top : null, into);
                return;
            case DecisionKind.Event:
                Event(a, topValid ? top : null, into);
                return;
            case DecisionKind.Rest:
            {
                NRestSiteRoom? rest = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.RestSiteRoom : null;
                if (rest != null && GodotObject.IsInstanceValid(rest))
                {
                    Add(into, a.Verb == Verb.Proceed
                        ? rest.ProceedButton
                        : Assist.FindAll<NRestSiteButton>(rest).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && ReferenceEquals(b.Option, a.Source.RestOption)), 0);
                }
                return;
            }
            case DecisionKind.Shop:
                Shop(a, into);
                return;
            case DecisionKind.Treasure:
            {
                NTreasureRoom? t = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.TreasureRoom : null;
                if (t == null || !GodotObject.IsInstanceValid(t))
                {
                    return;
                }
                if (a.Verb == Verb.OpenChest)
                {
                    Add(into, t._chestButton, 0);
                }
                else if (a.Verb == Verb.ChooseOption)
                {
                    var holders = t._relicCollection != null && GodotObject.IsInstanceValid(t._relicCollection) ? t._relicCollection.HoldersInUse : null;
                    Add(into, holders != null && a.Source.Index >= 0 && a.Source.Index < holders.Count ? holders[a.Source.Index] : null, 0);
                }
                else
                {
                    Add(into, t.ProceedButton, 0);
                }
                return;
            }
            case DecisionKind.Bundle when topValid && top is NChooseABundleSelectionScreen bs:
                if (bs._bundlePreviewContainer != null && GodotObject.IsInstanceValid(bs._bundlePreviewContainer) && bs._bundlePreviewContainer.Visible)
                {
                    bool same = a.Verb == Verb.ChooseOption && bs._selectedBundle != null && ReferenceEquals(bs._selectedBundle.Bundle, a.Source.Object);
                    Add(into, same ? bs._previewConfirmButton : bs._previewCancelButton, 0);
                }
                else
                {
                    Add(into, a.Verb == Verb.Skip
                        ? bs._skipButton
                        : Assist.FindAll<NCardBundle>(bs).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && ReferenceEquals(b.Bundle, a.Source.Object))?.Hitbox, 0);
                }
                return;
            case DecisionKind.Crystal when topValid && top is NCrystalSphereScreen cs:
            {
                CrystalSphereCell cell = (CrystalSphereCell)a.Source.Object!;
                CrystalSphereMinigame.CrystalSphereToolType tool = (CrystalSphereMinigame.CrystalSphereToolType)a.Aux;
                bool isBig = tool == CrystalSphereMinigame.CrystalSphereToolType.Big;
                List<NCrystalSphereCell> allCells = Assist.FindAll<NCrystalSphereCell>(cs);
                NCrystalSphereCell? center = allCells.FirstOrDefault(c => GodotObject.IsInstanceValid(c) && ReferenceEquals(c.Entity, cell));
                if (center != null)
                {
                    Control[]? group = null;
                    if (isBig)
                    {
                        List<Control> footprint = new List<Control>(9);
                        for (int i = 0; i < allCells.Count; i++)
                        {
                            NCrystalSphereCell nc = allCells[i];
                            if (GodotObject.IsInstanceValid(nc) && nc.Entity != null
                                && Math.Abs(nc.Entity.X - cell.X) <= 1
                                && Math.Abs(nc.Entity.Y - cell.Y) <= 1)
                            {
                                footprint.Add(nc);
                            }
                        }
                        if (footprint.Count > 1)
                        {
                            group = footprint.ToArray();
                        }
                    }
                    bool zh = Labels.Chinese;
                    into.Add(new UiTarget
                    {
                        Node = center,
                        Role = 0,
                        GroupNodes = group,
                        CustomColor = isBig ? Hud.Gold : new Color(0.28f, 0.88f, 0.96f),
                        BadgeTag = isBig ? (zh ? "3×3大框 " : "3x3 ") : (zh ? "1×1小框 " : "1x1 "),
                    });
                }
                if (cs._entity.CrystalSphereTool != tool)
                {
                    Control? toolBtn = isBig ? cs._bigDivinationButton : cs._smallDivinationButton;
                    if (toolBtn != null && GodotObject.IsInstanceValid(toolBtn))
                    {
                        bool zh = Labels.Chinese;
                        into.Add(new UiTarget
                        {
                            Node = toolBtn,
                            Role = 2,
                            CustomColor = isBig ? Hud.Gold : new Color(0.28f, 0.88f, 0.96f),
                            BadgeTag = isBig ? (zh ? "切3×3大框" : "Use 3x3") : (zh ? "切1×1小框" : "Use 1x1"),
                        });
                    }
                }
                return;
            }
        }
    }

    private static void CardSelect(LegalAction a, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? b, IOverlayScreen? top, List<UiTarget> into)
    {
        bool handMode = selKind is CardSelectKind.Hand or CardSelectKind.HandDiscard or CardSelectKind.HandUpgrade;
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand != null && !GodotObject.IsInstanceValid(hand))
        {
            hand = null;
        }
        switch (a.Verb)
        {
            case Verb.SelectCard:
            {
                HashSet<CardModel> instances = new HashSet<CardModel>();
                if (b != null)
                {
                    foreach (CardModel c in b.Raw)
                    {
                        if (b.OrdinalOf(c) == a.Source.Index && !picked.Contains(c))
                        {
                            instances.Add(c);
                        }
                    }
                }
                else
                {
                    instances.Add(a.Source.Card);
                }
                if (handMode)
                {
                    Add(into, hand?.ActiveHolders.FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardNode?.Model is CardModel cm && instances.Contains(cm))?.Hitbox, 0, isCard: true);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindAll<NCardHolder>(screen).FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardModel != null && instances.Contains(h.CardModel) && h.IsVisibleInTree())?.Hitbox, 0, isCard: true);
                }
                return;
            }
            case Verb.ConfirmSelection:
                if (handMode)
                {
                    Add(into, hand?._selectModeConfirmButton, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindDeckConfirmButton(screen, preferPreview: true), 0);
                }
                return;
            case Verb.Skip:
                if (top is NChooseACardSelectionScreen choose && GodotObject.IsInstanceValid(choose))
                {
                    Add(into, choose._skipButton, 0);
                }
                else if (handMode)
                {
                    Add(into, hand?._selectModeConfirmButton, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindDeckConfirmButton(screen, preferPreview: true), 0);
                }
                return;
            case Verb.Cancel:
                if (top is Node s && GodotObject.IsInstanceValid(s))
                {
                    Assist.FindDeckCancelButtons(s, out NBackButton? previewCancel, out NBackButton? closeBtn);
                    Control? target = Assist.Clickable(previewCancel)
                        ? previewCancel
                        : Assist.Clickable(closeBtn)
                            ? closeBtn
                            : Assist.FindAll<NBackButton>(s).FirstOrDefault(Assist.Clickable);
                    Add(into, target, 0);
                }
                return;
        }
    }

    private static void Event(LegalAction a, IOverlayScreen? top, List<UiTarget> into)
    {
        if (a.Verb == Verb.Proceed && top is NCrystalSphereScreen crystal && GodotObject.IsInstanceValid(crystal))
        {
            Add(into, crystal._proceedButton, 0);
            return;
        }
        NEventRoom? ev = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.EventRoom : null;
        if (ev == null || !GodotObject.IsInstanceValid(ev) || ev.Layout == null || !GodotObject.IsInstanceValid(ev.Layout))
        {
            return;
        }
        if (ev.Layout is NAncientEventLayout anc && GodotObject.IsInstanceValid(anc)
            && anc._dialogueHitbox is Control hit && GodotObject.IsInstanceValid(hit)
            && hit.Visible && (hit is not MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl cc || cc.IsEnabled))
        {
            Add(into, hit, 0);
            return;
        }
        List<NEventOptionButton> buttons = ev.Layout.OptionButtons.Where(b => GodotObject.IsInstanceValid(b) && b.Option != null && !b.IsQueuedForDeletion()).ToList();
        Add(into, a.Verb == Verb.Proceed ? buttons.FirstOrDefault(b => b.IsVisibleInTree()) : buttons.FirstOrDefault(b => ReferenceEquals(b.Option, a.Source.EventOption)), 0);
    }

    private static void Shop(LegalAction a, List<UiTarget> into)
    {
        NRun? nrun = NRun.Instance;
        if (nrun == null || !GodotObject.IsInstanceValid(nrun))
        {
            return;
        }
        NMerchantRoom? room = nrun.MerchantRoom;
        if (room != null && !GodotObject.IsInstanceValid(room))
        {
            room = null;
        }
        NFakeMerchant? fake = nrun.EventRoom != null && GodotObject.IsInstanceValid(nrun.EventRoom) ? nrun.EventRoom.CustomEventNode as NFakeMerchant : null;
        if (fake != null && !GodotObject.IsInstanceValid(fake))
        {
            fake = null;
        }
        NMerchantInventory? inv = room != null ? room.Inventory : fake?.Inventory;
        if (inv != null && !GodotObject.IsInstanceValid(inv))
        {
            inv = null;
        }
        if (a.Verb == Verb.Proceed)
        {
            // leaving with the inventory open starts with its close button; the proceed button is marked once it is closed
            Add(into, inv != null && inv.IsOpen ? inv._backButton : room != null ? room.ProceedButton : fake?._proceedButton, 0);
            return;
        }
        if (inv != null && inv.IsOpen)
        {
            // the slot's click area: the slot root's own rect does not match the card / relic / potion drawn in it
            Add(into, Assist.FindAll<NMerchantSlot>(inv).FirstOrDefault(s => GodotObject.IsInstanceValid(s) && ReferenceEquals(s.Entry, a.Source.Object))?.Hitbox, 0);
            return;
        }
        // the inventory is closed: the merchant opens it
        Add(into, room != null ? room.MerchantButton : fake?.MerchantButton, 0);
    }

    private static Control? HandHolder(CardModel card)
    {
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand == null || !GodotObject.IsInstanceValid(hand))
        {
            return null;
        }
        return hand.ActiveHolders.FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardNode != null && h.CardNode.Model == card)?.Hitbox;
    }

    private static Control? CreatureNode(GameRef target)
    {
        if (target.IsNone)
        {
            return null;
        }
        NCombatRoom? combat = NCombatRoom.Instance;
        if (combat == null || !GodotObject.IsInstanceValid(combat))
        {
            return null;
        }
        return combat.GetCreatureNode(target.Creature)?.Hitbox;
    }

    private static int IndexOf<T>(IReadOnlyList<T> list, object? o)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], o))
            {
                return i;
            }
        }
        return -1;
    }

    private static void Add(List<UiTarget> into, Control? node, int role, bool isCard = false)
    {
        if (node != null && GodotObject.IsInstanceValid(node))
        {
            into.Add(new UiTarget { Node = node, Role = role, IsCard = isCard });
        }
    }
}

/// <summary>One hop of the projected Act route on <see cref="NMapScreen"/>.</summary>
public readonly struct MapRouteStop
{
    public readonly int Col;
    public readonly int Row;
    public readonly int Hop;
    public readonly int? Hp;

    public MapRouteStop(int col, int row, int hop, int? hp)
    {
        Col = col;
        Row = row;
        Hop = hop;
        Hp = hp;
    }
}

/// <summary>
/// Clean, crisp outline frames on the game's own UI + projected Act map route overlay:
///   - The recommended #1 action gets a crisp hollow line border (ZERO frosted fill, ZERO blurry shadow glow)
///     plus a compact badge ("★ 92%").
///   - Any optional runner-up marks (#2/#3, off by default) are faint badge-only tags — never competing colored boxes.
///   - On the Act map, draws the full SpireNet-projected route line to the Boss directly behind map icons.
/// </summary>
public sealed class Highlighter
{
    private const int RouteNumberedHops = 3;
    private static readonly Color VividGold = new Color(1.0f, 0.88f, 0.32f, 1.0f);
    private static readonly Color ContrastRimColor = new Color(0.05f, 0.04f, 0.01f, 0.94f);

    private sealed class Mark
    {
        public Panel OuterFrame = null!;
        public StyleBoxFlat OuterStyle = null!;
        public Panel Frame = null!;
        public StyleBoxFlat Style = null!;
        public Label Badge = null!;
        public Control? Node;
        public Control[]? GroupNodes;
        public int Rank;
        public int Role;
        public bool BadgeOnly;
        public bool IsCard;
        public float OuterExtraPx;
    }

    private sealed class RouteLabelAnchor
    {
        public Label Label = null!;
        public Control Point = null!;
        public float DY;
    }

    private readonly CanvasLayer _layer;
    private readonly List<Mark> _marks = new List<Mark>();
    private readonly List<UiTarget> _tmp = new List<UiTarget>(4);
    private readonly List<Control> _routePoints = new List<Control>(20);
    private readonly List<RouteLabelAnchor> _routeLabels = new List<RouteLabelAnchor>(6);
    private Line2D? _routeLine;
    private readonly float _scale;
    private int _used;
    private double _pulseTime;

    public bool Enabled = true;
    public bool ShowMapRoute = true;

    public Highlighter(Node parent, float scale)
    {
        _scale = scale;
        _layer = new CanvasLayer { Layer = 89, Name = "SpireAdvisorHighlights" };
        parent.AddChild(_layer);
    }

    public void Dispose()
    {
        Clear();
        if (GodotObject.IsInstanceValid(_layer))
        {
            _layer.GetParent()?.RemoveChild(_layer);
            _layer.QueueFree();
        }
    }

    /// <summary>For the coverage check of the test driver: the recommended action resolved to a game node, and a mark of it is on screen.</summary>
    public (bool resolved, bool visible, string nodes) TopStatus()
    {
        bool resolved = false, visible = false;
        List<string> names = new List<string>();
        for (int i = 0; i < _used; i++)
        {
            Mark m = _marks[i];
            if (m.Rank != 0 || m.Role != 0)
            {
                continue;
            }
            resolved = true;
            visible |= m.Frame.Visible || m.Badge.Visible;
            names.Add(m.Node == null ? "null" : m.Node.GetType().Name + (GodotObject.IsInstanceValid(m.Node) ? " " + ScreenRect(m.Node).Size : " (freed)"));
        }
        return (resolved, visible, string.Join(", ", names));
    }

    public void Clear()
    {
        for (int i = 0; i < _used; i++)
        {
            _marks[i].Node = null;
            _marks[i].GroupNodes = null;
            _marks[i].OuterFrame.Visible = false;
            _marks[i].Frame.Visible = false;
            _marks[i].Badge.Visible = false;
        }
        _used = 0;
        ClearMapRoute();
    }

    public void ClearMapRoute()
    {
        for (int i = 0; i < _routeLabels.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_routeLabels[i].Label))
            {
                _routeLabels[i].Label.GetParent()?.RemoveChild(_routeLabels[i].Label);
                _routeLabels[i].Label.QueueFree();
            }
        }
        _routeLabels.Clear();
        _routePoints.Clear();
        if (_routeLine != null)
        {
            if (GodotObject.IsInstanceValid(_routeLine))
            {
                _routeLine.GetParent()?.RemoveChild(_routeLine);
                _routeLine.QueueFree();
            }
            _routeLine = null;
        }
    }

    /// <summary>
    /// Draws the projected full-act route polyline directly inside <see cref="NMapScreen"/> behind map icons
    /// (so it scrolls natively with the map and passes underneath the top bar), plus concise hop numbers (1..3)
    /// and projected arrival HP at the end stop.
    /// </summary>
    public void SetMapRoute(IReadOnlyList<MapRouteStop>? stops)
    {
        ClearMapRoute();
        if (!Enabled || !ShowMapRoute || stops == null || stops.Count < 2)
        {
            return;
        }
        NMapScreen? map = NMapScreen.Instance;
        if (map == null || !GodotObject.IsInstanceValid(map) || !map.IsOpen || !map.IsVisibleInTree())
        {
            return;
        }
        Dictionary<(int col, int row), NMapPoint> byCoord = new Dictionary<(int, int), NMapPoint>();
        foreach (NMapPoint mp in Assist.FindAll<NMapPoint>(map))
        {
            if (GodotObject.IsInstanceValid(mp) && mp.Point != null)
            {
                byCoord[(mp.Point.coord.col, mp.Point.coord.row)] = mp;
            }
        }
        if (byCoord.Count == 0)
        {
            return;
        }
        Color routeGold = new Color(1.0f, 0.86f, 0.34f, 0.90f);
        MapRouteStop? lastDrawn = null;
        NMapPoint? lastPoint = null;
        for (int i = 0; i < stops.Count; i++)
        {
            MapRouteStop s = stops[i];
            if (!byCoord.TryGetValue((s.Col, s.Row), out NMapPoint? pt))
            {
                continue;
            }
            _routePoints.Add(pt);
            lastDrawn = s;
            lastPoint = pt;
            if (s.Hop > 0 && s.Hop <= RouteNumberedHops)
            {
                AddRouteLabel(pt, s.Hop.ToString(), routeGold, dy: 30f * _scale);
            }
        }
        if (_routePoints.Count < 2)
        {
            ClearMapRoute();
            return;
        }
        if (lastDrawn.HasValue && lastDrawn.Value.Hp.HasValue && lastDrawn.Value.Hop > RouteNumberedHops && lastPoint != null)
        {
            AddRouteLabel(lastPoint, lastDrawn.Value.Hp.Value + " HP", routeGold, dy: 30f * _scale);
        }

        Line2D line = new Line2D
        {
            Name = "SpireAdvisorMapRoute",
            Width = 4.5f * _scale,
            DefaultColor = new Color(1.0f, 0.85f, 0.30f, 0.62f),
            JointMode = Line2D.LineJointMode.Round,
            BeginCapMode = Line2D.LineCapMode.Round,
            EndCapMode = Line2D.LineCapMode.Round,
            Antialiased = true,
        };
        Node? host = _routePoints[0].GetParent();
        if (host is CanvasItem && GodotObject.IsInstanceValid(host))
        {
            host.AddChild(line);
            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(line) && line.GetParent() == host)
                {
                    host.MoveChild(line, 0);
                }
            }).CallDeferred();
        }
        else
        {
            _layer.AddChild(line);
        }
        _routeLine = line;
        UpdateMapRoute();
    }

    private void AddRouteLabel(Control point, string text, Color color, float dy)
    {
        Label lbl = new Label
        {
            Name = "SpireAdvisorRouteStop",
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Font? font = Hud.BoldFont ?? Hud.BodyFont;
        if (font != null)
        {
            lbl.AddThemeFontOverride("font", font);
        }
        lbl.AddThemeFontSizeOverride("font_size", Math.Max(11, (int)(13 * _scale)));
        lbl.AddThemeColorOverride("font_color", color);
        lbl.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.92f));
        lbl.AddThemeConstantOverride("outline_size", Math.Max(2, (int)(4 * _scale)));
        _layer.AddChild(lbl);
        _routeLabels.Add(new RouteLabelAnchor { Label = lbl, Point = point, DY = dy });
    }

    private void UpdateMapRoute()
    {
        NMapScreen? map = NMapScreen.Instance;
        bool mapVisible = Enabled && ShowMapRoute
            && map != null && GodotObject.IsInstanceValid(map) && map.IsOpen && map.IsVisibleInTree();
        if (_routeLine != null && GodotObject.IsInstanceValid(_routeLine))
        {
            if (!mapVisible || _routePoints.Count < 2)
            {
                _routeLine.Visible = false;
            }
            else
            {
                bool inMap = _routeLine.GetParent() is CanvasItem;
                Transform2D toLocal = inMap ? _routeLine.GetGlobalTransform().AffineInverse() : Transform2D.Identity;
                List<Vector2> pts = new List<Vector2>(_routePoints.Count);
                for (int i = 0; i < _routePoints.Count; i++)
                {
                    Control pt = _routePoints[i];
                    if (!GodotObject.IsInstanceValid(pt) || !pt.IsInsideTree() || !pt.IsVisibleInTree())
                    {
                        continue;
                    }
                    Vector2 c = inMap
                        ? toLocal * (pt.GetGlobalTransform() * (pt.Size * 0.5f))
                        : pt.GetGlobalTransformWithCanvas() * (pt.Size * 0.5f);
                    pts.Add(c);
                }
                _routeLine.Visible = pts.Count >= 2;
                if (pts.Count >= 2)
                {
                    _routeLine.Points = pts.ToArray();
                }
            }
        }
        float topBarCutoff = 62f * _scale;
        for (int i = 0; i < _routeLabels.Count; i++)
        {
            RouteLabelAnchor a = _routeLabels[i];
            if (!GodotObject.IsInstanceValid(a.Label))
            {
                continue;
            }
            bool alive = mapVisible && GodotObject.IsInstanceValid(a.Point) && a.Point.IsInsideTree() && a.Point.IsVisibleInTree();
            if (!alive)
            {
                a.Label.Visible = false;
                continue;
            }
            Vector2 centre = a.Point.GetGlobalTransformWithCanvas() * (a.Point.Size * 0.5f);
            a.Label.ResetSize();
            Vector2 sz = a.Label.Size;
            Vector2 pos = new Vector2(centre.X - sz.X * 0.5f, centre.Y + a.DY - sz.Y * 0.5f);
            a.Label.Position = pos;
            a.Label.Visible = pos.Y >= topBarCutoff;
        }
    }

    /// <summary>Marks the actions of <paramref name="ranked"/> (row index, probability, already merged by label) on the game UI.</summary>
    public void Set(DecisionKind kind, IReadOnlyList<LegalAction> actions, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? selection,
        IReadOnlyList<(int row, double prob)> ranked, bool auto)
    {
        // Clear marks only (keep active map route line intact when refreshing node rects on the same map screen).
        for (int i = 0; i < _used; i++)
        {
            _marks[i].Node = null;
            _marks[i].GroupNodes = null;
            _marks[i].OuterFrame.Visible = false;
            _marks[i].Frame.Visible = false;
            _marks[i].Badge.Visible = false;
        }
        _used = 0;
        if (!Enabled)
        {
            ClearMapRoute();
            return;
        }
        bool zh = Labels.Chinese;
        HashSet<Control> taken = new HashSet<Control>();
        for (int rank = 0; rank < ranked.Count; rank++)
        {
            // Never clutter the screen with negligible tail alternatives (< 8%).
            if (rank > 0 && ranked[rank].prob < 0.08)
            {
                continue;
            }
            LegalAction act = actions[ranked[rank].row];
            UiLocator.Find(kind, act, selKind, picked, selection, _tmp);
            foreach (UiTarget t in _tmp)
            {
                if (rank > 0 && t.Role != 0)
                {
                    continue; // only the recommended action's target or tool switch is framed
                }
                if (!taken.Add(t.Node))
                {
                    continue; // a better-ranked action already marks this node (e.g. the merchant for every purchase)
                }
                Mark m = Next();
                // Clean uncluttered UI: ONLY the #1 best option (plus its target / tool switch) gets an outline box.
                // Optional #2/#3 runner-ups are ALWAYS faint badge-only labels — zero competing colored boxes.
                m.BadgeOnly = rank > 0;
                m.Node = t.Node;
                m.GroupNodes = t.GroupNodes;
                m.Rank = rank;
                m.Role = t.Role;
                m.IsCard = t.IsCard;
                string pct = (ranked[rank].prob * 100).ToString(ranked[rank].prob >= 0.995 ? "0" : "0.0") + "%";
                string tag = t.BadgeTag ?? "";
                m.Badge.Text = t.Role == 1
                    ? (zh ? "目标" : "target")
                    : t.Role == 2
                        ? (string.IsNullOrEmpty(tag) ? (zh ? "切工具" : "tool") : tag)
                        : rank == 0
                            ? (auto ? (zh ? "自动 " : "auto ") : "★ ") + tag + pct
                            : $"#{rank + 1} {tag}{pct}";

                Color bestColor = t.CustomColor ?? VividGold;
                Color borderColor = t.Role == 1 ? new Color(0.96f, 0.44f, 0.36f, 1.0f) : bestColor;
                m.Style.BorderColor = borderColor;
                // Crisp hollow outline ONLY — zero frosted/tinted fill and zero blurry shadow halo.
                // OuterFrame adds a razor-sharp dark contrast rim around the vivid gold line so tilted cards pop clearly.
                m.Style.BgColor = new Color(0, 0, 0, 0);
                m.Style.ShadowSize = 0;
                int borderPx = t.Role == 1 ? 3 : (t.IsCard ? 4 : 3);
                int borderW = Math.Max(3, (int)Math.Round(borderPx * _scale));
                int cornerR = Math.Max(4, (int)Math.Round((t.IsCard ? 12 : 6) * _scale));
                int outerExtra = Math.Max(2, (int)Math.Round(2 * _scale));
                int innerRim = Math.Max(1, (int)Math.Round(1 * _scale));
                m.OuterExtraPx = outerExtra;
                m.Style.SetBorderWidthAll(borderW);
                m.Style.SetCornerRadiusAll(cornerR);

                m.OuterStyle.BgColor = new Color(0, 0, 0, 0);
                m.OuterStyle.ShadowSize = 0;
                m.OuterStyle.BorderColor = ContrastRimColor;
                m.OuterStyle.SetBorderWidthAll(borderW + outerExtra + innerRim);
                m.OuterStyle.SetCornerRadiusAll(cornerR + outerExtra);

                StyleBoxFlat badgeBox = (StyleBoxFlat)m.Badge.GetThemeStylebox("normal");
                if (rank == 0)
                {
                    m.Badge.AddThemeFontSizeOverride("font_size", Math.Max(12, (int)(14 * _scale)));
                    m.Badge.AddThemeColorOverride("font_color", t.Role == 1 ? Hud.Cream : bestColor);
                    badgeBox.BgColor = t.Role == 1
                        ? new Color(0.48f, 0.14f, 0.12f, 0.92f)
                        : new Color(0.05f, 0.06f, 0.09f, 0.92f);
                    badgeBox.BorderColor = new Color(borderColor, 0.95f);
                    badgeBox.SetBorderWidthAll(Math.Max(2, (int)Math.Round(1.5f * _scale)));
                }
                else
                {
                    // Faint, low-contrast runner-up tag so #2/#3 stay whisper-quiet.
                    m.Badge.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(11 * _scale)));
                    m.Badge.AddThemeColorOverride("font_color", new Color(0.86f, 0.86f, 0.88f, 0.56f));
                    badgeBox.BgColor = new Color(0.06f, 0.07f, 0.09f, 0.46f);
                    badgeBox.BorderColor = new Color(0, 0, 0, 0);
                    badgeBox.SetBorderWidthAll(0);
                }
            }
        }
        // the recommended action's frame and badge are drawn last, i.e. on top of neighbouring marks (small crystal cells)
        for (int i = 0; i < _used; i++)
        {
            if (_marks[i].Rank == 0)
            {
                _layer.MoveChild(_marks[i].OuterFrame, -1);
                _layer.MoveChild(_marks[i].Frame, -1);
                _layer.MoveChild(_marks[i].Badge, -1);
            }
        }
        Update(0);
    }

    private Mark Next()
    {
        if (_used == _marks.Count)
        {
            Mark m = new Mark();
            m.OuterStyle = new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0), ShadowSize = 0, BorderColor = ContrastRimColor };
            m.OuterStyle.SetCornerRadiusAll((int)(8 * _scale));
            m.OuterFrame = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
            m.OuterFrame.AddThemeStyleboxOverride("panel", m.OuterStyle);
            _layer.AddChild(m.OuterFrame);

            m.Style = new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0), ShadowSize = 0 };
            m.Style.SetCornerRadiusAll((int)(6 * _scale));
            m.Frame = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
            m.Frame.AddThemeStyleboxOverride("panel", m.Style);
            _layer.AddChild(m.Frame);
            m.Badge = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
            StyleBoxFlat bb = new StyleBoxFlat();
            bb.SetCornerRadiusAll((int)(4 * _scale));
            bb.ContentMarginLeft = bb.ContentMarginRight = 6 * _scale;
            bb.ContentMarginTop = bb.ContentMarginBottom = 2 * _scale;
            m.Badge.AddThemeStyleboxOverride("normal", bb);
            m.Badge.AddThemeFontSizeOverride("font_size", Math.Max(12, (int)(14 * _scale)));
            Font? font = Hud.BoldFont ?? Hud.BodyFont;
            if (font != null)
            {
                m.Badge.AddThemeFontOverride("font", font);
            }
            _layer.AddChild(m.Badge);
            _marks.Add(m);
        }
        return _marks[_used++];
    }

    /// <summary>Every frame: follow the nodes (including rotated hand-fan cards), update the projected map route, hide off-screen nodes.</summary>
    public void Update(double delta)
    {
        if (delta > 0 && delta < 0.25)
        {
            _pulseTime += delta;
        }
        float goldPulse = 0.88f + 0.12f * (0.5f + 0.5f * MathF.Sin((float)_pulseTime * 4.5f));
        UpdateMapRoute();
        for (int i = 0; i < _used; i++)
        {
            Mark m = _marks[i];
            Control? n = m.Node;
            if (n == null || !GodotObject.IsInstanceValid(n) || !n.IsVisibleInTree())
            {
                m.OuterFrame.Visible = false;
                m.Frame.Visible = false;
                m.Badge.Visible = false;
                continue;
            }
            bool useGroup = m.GroupNodes != null && m.GroupNodes.Length > 0;
            OrientedBox2D box;
            Rect2 r;
            if (useGroup)
            {
                r = ScreenRect(n);
                Rect2? union = r.Size.X >= 4 && r.Size.Y >= 4 ? r : (Rect2?)null;
                for (int g = 0; g < m.GroupNodes!.Length; g++)
                {
                    Control gn = m.GroupNodes[g];
                    if (gn != null && GodotObject.IsInstanceValid(gn) && gn.IsVisibleInTree())
                    {
                        Rect2 gr = ScreenRect(gn);
                        if (gr.Size.X >= 4 && gr.Size.Y >= 4)
                        {
                            union = union.HasValue ? union.Value.Merge(gr) : gr;
                        }
                    }
                }
                if (union.HasValue)
                {
                    r = union.Value;
                }
                box = HighlightGeometry.FromCorners(
                    r.Position.X, r.Position.Y,
                    r.End.X, r.Position.Y,
                    r.Position.X, r.End.Y,
                    r.End.X, r.End.Y);
            }
            else
            {
                box = ScreenOrientedBox(n);
                r = new Rect2(box.AabbX, box.AabbY, box.AabbW, box.AabbH);
            }
            if (!box.IsValid)
            {
                m.OuterFrame.Visible = false;
                m.Frame.Visible = false;
                m.Badge.Visible = false;
                continue;
            }

            // Wide rows (event options, rewards, rest buttons) are stacked: the frame stays inside the row, the badge sits
            // inside its right end; compact things (cards, map nodes, enemies) get a snug margin and the badge above them.
            bool wide = !m.IsCard && box.Width > 2.5f * box.Height;
            float pad = wide ? 0f : (m.IsCard ? 3f * _scale : 4f * _scale);
            float outerExtra = wide ? Math.Max(1f, MathF.Round(1f * _scale)) : m.OuterExtraPx;

            if (!useGroup && box.HasTilt)
            {
                Vector2 fSize = new Vector2(box.Width + 2f * pad, box.Height + 2f * pad);
                Vector2 fPivot = fSize * 0.5f;
                Vector2 center = new Vector2(box.CenterX, box.CenterY);
                m.Frame.Size = fSize;
                m.Frame.PivotOffset = fPivot;
                m.Frame.Position = center - fPivot;
                m.Frame.Rotation = box.AngleRad;

                Vector2 oSize = fSize + new Vector2(2f * outerExtra, 2f * outerExtra);
                Vector2 oPivot = oSize * 0.5f;
                m.OuterFrame.Size = oSize;
                m.OuterFrame.PivotOffset = oPivot;
                m.OuterFrame.Position = center - oPivot;
                m.OuterFrame.Rotation = box.AngleRad;
            }
            else
            {
                Vector2 fPos = new Vector2(r.Position.X - pad, r.Position.Y - pad);
                Vector2 fSize = new Vector2(r.Size.X + 2f * pad, r.Size.Y + 2f * pad);
                m.Frame.Rotation = 0f;
                m.Frame.PivotOffset = Vector2.Zero;
                m.Frame.Position = fPos;
                m.Frame.Size = fSize;

                m.OuterFrame.Rotation = 0f;
                m.OuterFrame.PivotOffset = Vector2.Zero;
                m.OuterFrame.Position = fPos - new Vector2(outerExtra, outerExtra);
                m.OuterFrame.Size = fSize + new Vector2(2f * outerExtra, 2f * outerExtra);
            }

            m.OuterFrame.Modulate = new Color(1, 1, 1, 0.96f);
            m.Frame.Modulate = new Color(1, 1, 1, m.Rank == 0 ? goldPulse : 0.94f);
            m.OuterFrame.Visible = !m.BadgeOnly;
            m.Frame.Visible = !m.BadgeOnly;
            m.Badge.ResetSize();
            Vector2 bs = m.Badge.Size;
            Vector2 vp = n.GetViewportRect().Size;
            Vector2 pos;
            if (wide)
            {
                pos = new Vector2(r.End.X - bs.X - 10 * _scale, r.Position.Y + (r.Size.Y - bs.Y) * 0.5f);
                if (vp.X > 0) pos.X = Math.Clamp(pos.X, 0, Math.Max(0, vp.X - bs.X));
                if (vp.Y > 0) pos.Y = Math.Clamp(pos.Y, 0, Math.Max(0, vp.Y - bs.Y));
            }
            else
            {
                float edgeOffset = pad + outerExtra + 4f * _scale;
                (float bx, float by) = HighlightGeometry.PlaceCompactBadge(box, bs.X, bs.Y, edgeOffset, vp.X, vp.Y);
                pos = new Vector2(bx, by);
            }
            m.Badge.Position = pos;
            m.Badge.Visible = true;
        }
    }

    /// <summary>The node's oriented bounding box in viewport coordinates (preserving hand-fan card rotation &amp; scale).</summary>
    private static OrientedBox2D ScreenOrientedBox(Control c)
    {
        OrientedBox2D own = OwnOrientedBox(c);
        if (own.IsValid)
        {
            return own;
        }
        Rect2 r = ScreenRect(c);
        return HighlightGeometry.FromCorners(
            r.Position.X, r.Position.Y,
            r.End.X, r.Position.Y,
            r.Position.X, r.End.Y,
            r.End.X, r.End.Y);
    }

    private static OrientedBox2D OwnOrientedBox(Control c)
    {
        Transform2D t = c.GetGlobalTransformWithCanvas();
        Vector2 s = c.Size;
        Vector2 tl = t * Vector2.Zero;
        Vector2 tr = t * new Vector2(s.X, 0);
        Vector2 bl = t * new Vector2(0, s.Y);
        Vector2 br = t * s;
        return HighlightGeometry.FromCorners(tl.X, tl.Y, tr.X, tr.Y, bl.X, bl.Y, br.X, br.Y);
    }

    /// <summary>The node's bounding box in viewport coordinates (the space of the mod's CanvasLayer), rotation / scale included.</summary>
    private static Rect2 ScreenRect(Control c)
    {
        Rect2 own = OwnRect(c);
        if (own.Size.X >= 4 && own.Size.Y >= 4)
        {
            return own;
        }
        // a container without a size of its own (card holders, shop slots ...): its click area, else its visible children
        Rect2? union = null;
        ChildRects(c, 0, ref union);
        return union ?? own;
    }

    private static void ChildRects(Node n, int depth, ref Rect2? union)
    {
        if (depth > 4)
        {
            return;
        }
        foreach (Node child in n.GetChildren())
        {
            if (child is not Control cc || !cc.IsVisibleInTree())
            {
                continue;
            }
            Rect2 r = OwnRect(cc);
            if (r.Size.X >= 4 && r.Size.Y >= 4)
            {
                union = union.HasValue ? union.Value.Merge(r) : r;
                continue;
            }
            ChildRects(cc, depth + 1, ref union);
        }
    }

    private static Rect2 OwnRect(Control c)
    {
        Transform2D t = c.GetGlobalTransformWithCanvas();
        Vector2 s = c.Size;
        Vector2 a = t * Vector2.Zero, b = t * new Vector2(s.X, 0), d = t * new Vector2(0, s.Y), e = t * s;
        float minX = Math.Min(Math.Min(a.X, b.X), Math.Min(d.X, e.X)), maxX = Math.Max(Math.Max(a.X, b.X), Math.Max(d.X, e.X));
        float minY = Math.Min(Math.Min(a.Y, b.Y), Math.Min(d.Y, e.Y)), maxY = Math.Max(Math.Max(a.Y, b.Y), Math.Max(d.Y, e.Y));
        return new Rect2(minX, minY, maxX - minX, maxY - minY);
    }
}
