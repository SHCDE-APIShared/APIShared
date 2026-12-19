using ExtendedData;
using ExtendedData.Core;
using Noesis;
using System;
using System.Linq;
using System.Globalization;
using APIShared.Localization;
using MessagePack;

namespace APIShared.ModSettings
{
    /// <summary>Marks a dedicated authoring ComboBox with "mod GUID|property,property" or "mod GUID|*".
    /// Attach once when constructing the settings view on the Unity thread. The selector owns only
    /// the mission export rule. The original setting, permission and binding remain under mod control.</summary>
    public static class TrailRule
    {
        /// <summary>Stable GUID and host property names, independent of translated captions.</summary>
        public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
            "Key", typeof(string), typeof(TrailRule), new PropertyMetadata(string.Empty, Attach));
        /// <summary>Reads the selector identity.</summary>
        public static string GetKey(DependencyObject value) => (string)value.GetValue(KeyProperty);
        /// <summary>Assigns the selector identity at view creation.</summary>
        public static void SetKey(DependencyObject value, string key) => value.SetValue(KeyProperty, key);

        /// <summary>Marks an input container with the same identity as its rule selector.
        /// Use a separate wrapper when the control has its own enabled or opacity binding.</summary>
        public static readonly DependencyProperty InputProperty = DependencyProperty.RegisterAttached(
            "Input", typeof(string), typeof(TrailRule), new PropertyMetadata(string.Empty, AttachInput));
        /// <summary>Reads the input group identity.</summary>
        public static string GetInput(DependencyObject value) => (string)value.GetValue(InputProperty);
        /// <summary>Sets the input identity once when the view is created.</summary>
        public static void SetInput(DependencyObject value, string key) => value.SetValue(InputProperty, key);

        private static void AttachInput(DependencyObject target, DependencyPropertyChangedEventArgs args)
        {
            if (!(target is FrameworkElement element) || !(args.NewValue is string key) ||
                !string.IsNullOrEmpty(args.OldValue as string)) return;
            var pair = key.Split('|');
            if (pair.Length != 2) return;
            var names = pair[1].Split(',');
            ExtendedDataSettingsViewModel model = null;
            bool locked = false;
            void Update()
            {
                bool freeze = model?.Authoring == true && model.Participant(pair[0]) != null &&
                    names.Any(name => model.GetTrailPropertyMode(pair[0], name) != TrailSettingMode.Fixed);
                if (locked == freeze) return;
                locked = freeze;
                if (freeze)
                {
                    element.IsEnabled = false;
                    element.Opacity = 0.52f;
                }
                else
                {
                    element.ClearValue(UIElement.IsEnabledProperty);
                    element.ClearValue(UIElement.OpacityProperty);
                }
            }
            element.Loaded += (_, __) =>
            {
                if (model != null || TrailIntegration.Settings == null) return;
                model = TrailIntegration.Settings;
                model.RuleChanged += Update;
                Update();
            };
            element.Unloaded += (_, __) =>
            {
                if (model != null) model.RuleChanged -= Update;
                model = null;
                Update();
            };
        }

        private static void Attach(DependencyObject target, DependencyPropertyChangedEventArgs args)
        {
            if (!(target is ComboBox box) || !(args.NewValue is string key)) return;
            var pair = key.Split('|');
            if (pair.Length != 2 || !string.IsNullOrEmpty(args.OldValue as string)) return;
            var selector = new Selector(box, pair[0], pair[1]);
            box.Loaded += selector.Load;
            box.Unloaded += selector.Unload;
        }

        private sealed class Selector
        {
            private readonly ComboBox box;
            private readonly string id, key;
            private string[] names = Array.Empty<string>();
            private bool refreshing, initialized;
            private ExtendedDataSettingsViewModel model;
            internal Selector(ComboBox box, string id, string key)
            {
                this.box = box;
                this.id = id;
                this.key = key;
            }
            internal void Load(object sender, RoutedEventArgs args)
            {
                if (model != null) return;
                model = TrailIntegration.Settings;
                if (model == null) return;
                model.RuleChanged += Refresh;
                Refresh();
                box.SelectionChanged += Selected;
            }
            internal void Unload(object sender, RoutedEventArgs args)
            {
                box.SelectionChanged -= Selected;
                if (model != null) model.RuleChanged -= Refresh;
                model = null;
                initialized = false;
            }
            private void Selected(object sender, SelectionChangedEventArgs args)
            {
                if (model == null || refreshing || box.SelectedIndex < 0 || box.SelectedIndex > 2) return;
                model.ChangeRules(id, names, (TrailSettingMode)box.SelectedIndex);
            }
            private void Refresh()
            {
                var info = model.Participant(id);
                if (!model.Authoring || info == null)
                {
                    box.Visibility = Visibility.Collapsed;
                    initialized = false;
                    return;
                }
                refreshing = true;
                try
                {
                    if (!initialized)
                    {
                        var known = info.Properties.Select(p => p.Name).Where(n => model.IsWritableRule(info.Endpoint, n));
                        names = (key == "*" ? known : known.Intersect(key.Split(','), StringComparer.Ordinal)).ToArray();
                        if (names.Length == 0) { box.Visibility = Visibility.Collapsed; return; }
                        string prefix = key == "*" ? UiText.Get("Trail.Rule.Prefix") + " " : "";
                        box.ItemsSource = new[] {
                            new ComboBoxItem { Content = prefix + UiText.Get("Trail.Rule.Standard") },
                            new ComboBoxItem { Content = prefix + UiText.Get("Trail.Rule.Player") },
                            new ComboBoxItem { Content = prefix + UiText.Get("Trail.Rule.Author") },
                            new ComboBoxItem { Content = prefix + UiText.Get("ExtendedData.Mode.Mixed"), IsEnabled = false }
                        };
                        if (ToolTipService.GetToolTip(box) is ToolTip tip)
                            tip.Content = UiText.Get(key == "*" ? "Trail.Rule.All" : "Trail.Rule.Help") + DefaultText(info);
                        initialized = true;
                    }
                    var first = model.GetTrailPropertyMode(id, names[0]);
                    box.SelectedIndex = names.All(n => model.GetTrailPropertyMode(id, n) == first) ? (int)first : 3;
                    box.Visibility = Visibility.Visible;
                }
                finally { refreshing = false; }
            }
            private string DefaultText(TrailModCompatibilityInfo info)
            {
                if (key == "*" || names.Length != 1 || !(info.Endpoint is IModSettingsWorkingCopyEndpoint source)) return "";
                var property = info.Properties.First(p => p.Name == names[0]);
                var type = property.PropertyType;
                if (!type.IsPrimitive && type != typeof(decimal) && !type.IsEnum) return "";
                try
                {
                    if (!model.TryGetDefault(id, source, property.Name, out var bytes)) return "";
                    object value = MessagePackSerializer.Deserialize(type, bytes);
                    string label = value is bool flag ? UiText.Get(flag ? "Trail.Rule.On" : "Trail.Rule.Off")
                        : Convert.ToString(value, CultureInfo.CurrentCulture);
                    return "\n" + UiText.Get("Trail.Rule.Default") + " " + label;
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); return ""; }
            }
        }
    }
}
