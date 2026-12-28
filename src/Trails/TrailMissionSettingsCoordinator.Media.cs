using RuntimeFile = global::APIShared.Internal.RuntimeFile;
using RuntimeDirectory = global::APIShared.Internal.RuntimeDirectory;
using Noesis;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Path = System.IO.Path;

namespace ExtendedData
{
    internal sealed partial class TrailMissionSettingsCoordinator
    {
        private const string MediaExportMarker = Core.TrailAuthoringSetup.MediaExportMarker;
        private CheckBox lordMediaExportCheckbox;
        private static bool IsMakerMediaEnabled() => RuntimeFile.Exists(Path.Combine(ConfigSettings.GetUserTrailMakerPath(), MediaExportMarker));
        private static void SetMakerMediaEnabled(bool enabled) => SetMediaExportMarker(ConfigSettings.GetUserTrailMakerPath(), enabled);
        private static void SetMediaExportMarker(string root, bool enabled)
        {
            string path = Path.Combine(root, MediaExportMarker);
            if (enabled) { RuntimeDirectory.CreateDirectory(root); RuntimeFile.WriteAllText(path, "enabled\r\n", new UTF8Encoding(false)); }
            else if (RuntimeFile.Exists(path)) RuntimeFile.Delete(path);
        }
        private CheckBox CreateLordMediaCheckbox(CheckBox coopCheckbox)
        {
            var checkbox = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = APIShared.Localization.UiText.Get("ExtendedData.EmbedLordMedia"),
                    TextWrapping = TextWrapping.Wrap,
                },
                IsChecked = IsMakerMediaEnabled(),
                Style = coopCheckbox.Style,
                FontSize = coopCheckbox.FontSize,
                MinHeight = coopCheckbox.Height,
                Foreground = new SolidColorBrush(Colors.Black),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
                ToolTip = APIShared.Internal.MenuToolTip.Create(APIShared.Localization.UiText.Get("ExtendedData.EmbedLordMediaHelp")),
                Visibility = coopCheckbox.Visibility,
            };
            ToolTipService.SetShowDuration(checkbox, APIShared.Internal.MenuToolTip.Duration);
            checkbox.Click += (_, __) => {
                try { if (EditorEnabled) SetMakerMediaEnabled(checkbox.IsChecked == true); }
                catch (Exception error) { TrailLog.Error(log, "lord-media-export-option", error.ToString()); }
                checkbox.IsChecked = IsMakerMediaEnabled();
            };
            return checkbox;
        }
        private static void CopyLordPresentationSources(string source, string destination)
        {
            if (!RuntimeDirectory.Exists(source)) return;
            var values = new List<LordPresentationData>();
            foreach (string trail in RuntimeDirectory.GetFiles(source, "*.trail"))
            {
                // Media hashes are verified below; mission binding is irrelevant for copying them.
                var requirements = TrailLordRequirements.ReadUnbound(trail, out _);
                if (requirements == null) continue;
                var presentations = requirements.Slots.Select(x => x.Presentation).Where(x => x != null).ToArray();
                TrailLordMediaStore.BindAndVerify(presentations, source); values.AddRange(presentations);
            }
            TrailLordMediaStore.Stage(values, destination);
            string marker = Path.Combine(source, MediaExportMarker), target = Path.Combine(destination, MediaExportMarker);
            if (RuntimeFile.Exists(marker)) RuntimeFile.Copy(marker, target, true);
            else if (RuntimeFile.Exists(target)) RuntimeFile.Delete(target);
        }
        private string LordMediaUploadSummary(string source)
        {
            try
            {
                string missions = RuntimeFile.Exists(Path.Combine(source, "cooptrail.json")) ? Path.Combine(source, "CoopMissions") : source;
                var values = new List<LordPresentationData>();
                if (RuntimeDirectory.Exists(missions)) foreach (string path in RuntimeDirectory.GetFiles(missions))
                {
                    if (!path.EndsWith(".trail", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".coopmission.json", StringComparison.OrdinalIgnoreCase)) continue;
                    var requirements = TrailLordRequirements.Read(path);
                    if (requirements != null) values.AddRange(requirements.Slots.Select(x => x.Presentation).Where(x => x != null));
                }
                return APIShared.Localization.UiText.Get(values.Any(x => x.MediaId != null && x.MediaHashes?.Count > 0)
                    ? "ExtendedData.LordMediaIncluded" : values.Any(x => x.MetadataJson != null)
                    ? "ExtendedData.LordMetadataOnly" : "ExtendedData.LordMetadataLegacy");
            }
            catch (Exception error)
            {
                TrailLog.Warning(log, "trail-upload-lord-summary", error.Message);
                return APIShared.Localization.UiText.Get("ExtendedData.ErrorPackageInvalid");
            }
        }
    }
}
