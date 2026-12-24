using System;
using System.Collections.Generic;
using System.ComponentModel;
using CrusaderDE;
using Noesis;
using APIShared.Localization;

namespace APIShared.Presentation
{
    /// <summary>Actual allocation. Hidden retains the opening request. Closed also covers rejected requests.</summary>
    public enum HudOverlayState
    {
        /// <summary>No open request.</summary>
        Closed,
        /// <summary>Open, but empty or suppressed.</summary>
        Hidden,
        /// <summary>Allocated space.</summary>
        Visible
    }

    /// <summary>One bottom-left panel. Call only on Unity. Registration survives HUD replacement.
    /// Attach fresh content for each HUD, detach at mission end. No simulation or network actions.</summary>
    public sealed class HudOverlay
    {
        private sealed class Entry : HudSlot
        {
            internal HudOverlay Owner;
            internal bool Notified;
            internal FrameworkElement Element;
        }

        private static readonly Entry vanilla = new Entry();
        private static readonly List<Entry> slots = new List<Entry> { vanilla };
        private static IUiFrameWorkRegistration work;
        private static MainViewModel main;
        private static Grid viewport;
        private static FrameworkElement buttons;
        private static long serial;
        private static string popup, replaced;
        private static bool openingObjectives;
        private static FrameworkElement suppressed;
        private static float savedOpacity;
        private static bool savedInput;
        private readonly Entry entry;
        private readonly string owner, id;
        private readonly int order;
        private readonly Action<HudOverlayState> changed;
        private readonly Func<string> title;
        private Canvas layer;
        private bool keep;
        private float lastBottom = -1, lastLeft = -1;
        private HudOverlay(string owner, string id, int order, Func<string> title, Action<HudOverlayState> changed)
        {
            this.owner = owner; this.id = id; this.order = order;
            this.title = title; this.changed = changed;
            entry = new Entry { Owner = this };
        }

        /// <summary>Register once per mod GUID and ID after APIShared startup. Lower order is nearer the
        /// bottom, then ordinal GUID and ID. The optional callback runs after placement changes on Unity.
        /// Duplicate or invalid registrations throw. Callbacks should defer further layout edits.</summary>
        public static HudOverlay Register(string ownerGuid, string overlayId, int order,
            Func<string> displayName, Action<HudOverlayState> onLayout = null)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid) || string.IsNullOrWhiteSpace(overlayId) || displayName == null)
                throw new ArgumentException("Overlay owner, ID and display name are required.");
            foreach (var slot in slots)
                if (slot.Owner?.owner == ownerGuid && slot.Owner.id == overlayId)
                    throw new ArgumentException("Duplicate overlay ID for " + ownerGuid);
            if (work == null)
            {
                if (!UiWorkRuntime.TryRegister(APISharedPlugin.PluginGuid, "overlay/layout", Arrange, 1000, out var scheduler, out string reason)
                    || !PresentationEvents.TryRegister(PresentationOperation.ExtendedFeaturesAction,
                        APISharedPlugin.PluginGuid, "overlay/admission", BeforePopup, null, out reason, int.MaxValue))
                    throw new InvalidOperationException(reason);
                work = scheduler;
            }
            var overlay = new HudOverlay(ownerGuid, overlayId, order, displayName, onLayout);
            int i = 1;
            for (; i < slots.Count; i++)
            {
                var other = slots[i].Owner;
                int compare = order.CompareTo(other.order);
                if (compare == 0) compare = string.CompareOrdinal(ownerGuid, other.owner);
                if (compare == 0) compare = string.CompareOrdinal(overlayId, other.id);
                if (compare < 0) break;
            }
            slots.Insert(i, overlay.entry);
            return overlay;
        }

        /// <summary>Attach fresh, unparented content using the side button host. Returns the owned
        /// viewport layer for related popups. Keep the content measurable while temporarily hidden.</summary>
        public Canvas Attach(FrameworkElement sideHost, FrameworkElement content)
        {
            if (content == null || VisualTreeHelper.GetParent(content) != null ||
                !(VisualTreeHelper.GetParent(sideHost) is Grid extras) || extras.Name != "HUD_ObjectivesPanel" ||
                !(VisualTreeHelper.GetParent(extras) is Grid parent) || !MainViewModel.viewModelLoaded)
                throw new ArgumentException("Expected unparented content and the current side HUD host.");
            Detach();
            if (viewport != parent)
            {
                Reset();
                viewport = parent;
                buttons = sideHost;
                buttons.SizeChanged += Size;
                buttons.IsVisibleChanged += VisibilityChanged;
                main = MainViewModel.Instance;
                main.PropertyChanged += Changed;
                parent.SizeChanged += Size;
                parent.Unloaded += Unloaded;
                if (main.HUDObjectives != null) main.HUDObjectives.SizeChanged += Size;
                if (main.HUDGoods != null) main.HUDGoods.SizeChanged += Size;
            }
            layer = new Canvas { ClipToBounds = false, Visibility = Visibility.Collapsed };
            Grid.SetRowSpan(layer, Math.Max(1, parent.RowDefinitions.Count));
            Grid.SetColumnSpan(layer, Math.Max(1, parent.ColumnDefinitions.Count));
            Panel.SetZIndex(layer, Panel.GetZIndex(extras));
            parent.Children.Insert(parent.Children.IndexOf(extras) + 1, layer);
            layer.Children.Add(content);
            entry.Element = content;
            content.IsVisibleChanged += VisibilityChanged;
            content.SizeChanged += Size;
            work.Request();
            return layer;
        }

        /// <summary>Logical request, including empty content and temporary suspension.</summary>
        public bool IsOpen => entry.Opened != 0;
        /// <summary>Result of the latest layout pass.</summary>
        public HudOverlayState State { get; private set; }

        /// <summary>Request admission after content has been measured. Empty panels reserve no space.
        /// A rejected nonempty request returns to Closed and displays a local message.</summary>
        public void Show(bool empty = false)
        {
            if (layer == null) throw new InvalidOperationException("Attach the overlay before opening.");
            if (IsOpen) return;
            entry.Opened = ++serial;
            entry.Pending = !empty;
            layer.Opacity = 0;
            layer.IsHitTestVisible = false;
            layer.Visibility = Visibility.Visible;
            work.Request();
        }

        /// <summary>Allow this panel while only the Vanilla HUD mode is off. Defaults to false.</summary>
        public void SetShowWhileHudHidden(bool enabled) { keep = enabled; work.Request(); }

        /// <summary>Cancel this request, including any pending automatic return.</summary>
        public void Hide()
        {
            entry.Close();
            entry.Notified = false;
            State = HudOverlayState.Closed;
            if (layer != null) layer.Visibility = Visibility.Collapsed;
            work.Request();
        }

        /// <summary>Release the current visual tree, retaining the process registration.</summary>
        public void Detach()
        {
            Hide();
            if (layer == null) return;
            entry.Element.IsVisibleChanged -= VisibilityChanged;
            entry.Element.SizeChanged -= Size;
            layer.Children.Remove(entry.Element);
            viewport?.Children.Remove(layer);
            entry.Element = null;
            layer = null;
            lastBottom = -1;
        }

        private static void Unloaded(object sender, RoutedEventArgs args)
        {
            if (sender == viewport) Reset();
        }
        private static void Reset()
        {
            if (viewport == null) return;
            RestorePopup();
            buttons.SizeChanged -= Size;
            buttons.IsVisibleChanged -= VisibilityChanged;
            buttons = null;
            viewport.SizeChanged -= Size;
            viewport.Unloaded -= Unloaded;
            main.PropertyChanged -= Changed;
            if (main.HUDObjectives != null) main.HUDObjectives.SizeChanged -= Size;
            if (main.HUDGoods != null) main.HUDGoods.SizeChanged -= Size;
            foreach (var slot in slots) slot.Owner?.Detach();
            vanilla.Close(); vanilla.Element = null; vanilla.Notified = false;
            viewport = null; main = null; popup = replaced = null; openingObjectives = false;
        }
        private static void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => work.Request();
        private static void Size(object sender, SizeChangedEventArgs args) => work.Request();
        private static void Changed(object sender, PropertyChangedEventArgs args)
        {
            switch (args.PropertyName)
            {
                case null: case "": case nameof(MainViewModel.Show_InGame): case nameof(MainViewModel.Show_InGameUI):
                case nameof(MainViewModel.Show_HUD_Extras_Button_Objectves):
                case nameof(MainViewModel.Show_HUD_Extras_Button_Freebuild):
                case nameof(MainViewModel.Show_HUD_Extras): case nameof(MainViewModel.Show_HUD_Goods):
                case nameof(MainViewModel.Show_HUD_Objectives): case nameof(MainViewModel.Show_HUD_IngameMenu):
                case nameof(MainViewModel.Show_HUD_Briefing): case nameof(MainViewModel.Show_HUD_MissionOver):
                    work.Request(); break;
            }
        }

        private static float PopupHeight(string kind)
        {
            // Objectives resets its root to zero on opening and sizes it from the row count later.
            if (kind == "Objectives") return main.HUDObjectives?.RefRoot?.Height ?? 0;
            var root = main.HUDGoods?.FindName("LayoutRoot") as FrameworkElement;
            return root?.Height ?? 0;
        }
        private static void BeforePopup(PresentationPreEventArgs args)
        {
            if (viewport == null || args.ViewModel != main || args.SkipOriginalFunction) return;
            string kind = args.Parameter as string;
            if (kind != "Goods" && kind != "Objectives") return;
            if (kind == "Goods" ? main.Show_HUD_Goods : main.Show_HUD_Objectives) return;
            if (kind == "Objectives")
            {
                // Its current root height belongs to the previous opening, not this request.
                openingObjectives = true;
                replaced = main.Show_HUD_Goods ? "Goods" : null;
                return;
            }
            float needed = PopupHeight(kind);
            foreach (var slot in slots)
                if (slot.Owner != null && slot.Visible) needed += slot.Height + HudStackLayout.Gap;
            if (needed <= viewport.ActualHeight || viewport.ActualHeight <= 0) return;
            args.SkipOriginalFunction = true;
            Notify(null, true, kind);
        }
        private static void RestorePopup()
        {
            if (suppressed == null) return;
            suppressed.Opacity = savedOpacity;
            suppressed.IsHitTestVisible = savedInput;
            suppressed = null;
        }
        private static void SyncPopup(bool enabled)
        {
            string kind = main.Show_HUD_Objectives ? "Objectives" : main.Show_HUD_Goods ? "Goods" : null;
            if (kind != popup)
            {
                RestorePopup();
                vanilla.Close(); vanilla.Notified = false;
                popup = kind;
                if (kind != null) vanilla.Opened = ++serial;
                vanilla.Pending = kind == "Objectives" && openingObjectives;
                openingObjectives = false;
            }
            vanilla.Eligible = enabled && kind != null;
            if (kind == null) return;
            vanilla.Element = kind == "Goods" ? (FrameworkElement)main.HUDGoods : main.HUDObjectives;
            // Vanilla owns horizontal sizing. Only reserve its vertical extent.
            vanilla.Resize(1, PopupHeight(kind));
        }

        private static void Arrange()
        {
            if (viewport == null || !viewport.IsLoaded || viewport.ActualHeight <= 0) return;
            bool normal = main.Show_InGame && main.Show_InGameUI && main.Show_HUD_Extras;
            bool minimal = !normal && SideHudVisibility.TryGetState(main, out var state) && state == SideHudVisibilityState.HiddenByHudMode;
            SyncPopup(normal);
            float buttonsTop = normal ? HudExtrasButtonLayout.BaseBottom(
                main.Show_HUD_Extras_Button_Objectves || main.Show_HUD_Extras_Button_Freebuild) : 0;
            if (normal && buttons.IsVisible) buttonsTop += buttons.ActualHeight;
            foreach (var slot in slots)
            {
                if (slot.Owner == null || slot.Element == null || slot.Opened == 0) continue;
                slot.Eligible = normal || (minimal && slot.Owner.keep);
                if (slot.Element.Visibility == Visibility.Collapsed) slot.Resize(0, 0);
                else slot.Resize(slot.Element.ActualWidth, slot.Element.ActualHeight);
            }
            HudStackLayout.Arrange(slots, viewport.ActualWidth, viewport.ActualHeight, buttonsTop);
            foreach (var slot in slots)
            {
                if (slot.Opened == 0) continue;
                bool blocked = slot.Eligible && !slot.Visible && slot.Height > 0 && slot.Width > 0;
                if (blocked && !slot.Notified) Notify(slot.Owner, slot.Rejected, popup);
                slot.Notified = blocked;
                if (slot.Owner != null) slot.Owner.Apply();
                else if (slot.Rejected)
                {
                    main.SetObjectivePopupState(false);
                    if (replaced == "Goods") main.SetGoodsPopupState(true);
                    replaced = null;
                    work.Request();
                }
                else if (!blocked) RestorePopup();
                else if (suppressed == null && slot.Element != null)
                {
                    suppressed = slot.Element;
                    savedInput = suppressed.IsHitTestVisible;
                    savedOpacity = suppressed.Opacity;
                    suppressed.IsHitTestVisible = false;
                    suppressed.Opacity = 0;
                }
            }
        }

        private void Apply()
        {
            var before = State;
            bool rejected = entry.Rejected;
            if (entry.Rejected) Hide();
            else
            {
                State = entry.Visible ? HudOverlayState.Visible : HudOverlayState.Hidden;
                layer.Opacity = entry.Visible ? 1 : 0;
                layer.IsHitTestVisible = entry.Visible;
                Canvas.SetLeft(entry.Element, entry.Left);
                Canvas.SetBottom(entry.Element, entry.Bottom);
            }
            if (!rejected && before == State && lastBottom == entry.Bottom && lastLeft == entry.Left) return;
            lastLeft = entry.Left;
            lastBottom = entry.Bottom;
            try { changed?.Invoke(State); }
            catch (Exception ex) { UiWorkRuntime.Report(owner + "/" + id, ex); }
        }
        private static void Notify(HudOverlay overlay, bool rejected, string kind)
        {
            try
            {
                string name = overlay == null ? UiText.Get("Overlay." + kind) : overlay.title();
                main.HUDMPChatMessages?.recieveIngameChat("HUD: ", 0,
                    UiText.Get(rejected ? "Overlay.Rejected" : "Overlay.Suspended", "Name", name), 6);
            }
            catch (Exception ex) { UiWorkRuntime.Report("overlay/notice", ex); }
        }
    }
}
