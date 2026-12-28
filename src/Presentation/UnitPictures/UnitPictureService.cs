using System;
using System.Collections.Generic;
using System.IO;
using APIShared.Internal;
using BepInEx.Logging;
using UnityEngine;

namespace APIShared.Presentation
{
    /// <summary>The atlas of one graphics group: sprites by frame number and the seven team-colour materials.</summary>
    internal sealed class UnitPictureSheet
    {
        internal UnitPictureSheet(IReadOnlyDictionary<int, Sprite> sprites, Material[] materials)
        { Sprites = sprites; Materials = materials; }
        internal IReadOnlyDictionary<int, Sprite> Sprites { get; }
        internal Material[] Materials { get; }
    }

    /// <summary>State-dependent unit pictures. Registration and paints run on the Unity main thread.</summary>
    internal sealed class UnitPictureService
    {
        private sealed class Entry
        {
            internal string Owner, Id;
            internal UnitPictureSelector Selector;
            internal Dictionary<int, UnitPictureSheet> Sheets;
            internal bool Failed;
        }

        private static UnitPictureService instance;
        internal static ManualLogSource Log;
        internal static UnitPictureService Instance =>
            instance ?? (instance = new UnitPictureService(new LordVariantGameWorld(() => Log, "unit-pictures"), LoadSheet));

        private readonly ILordVariantWorld world;
        private readonly Func<ILordVariantWorld, string, string, Action<string>, UnitPictureSheet> load;
        private readonly LordVariantUnitBindings units;
        private readonly HashSet<int> painted = new HashSet<int>();
        private Entry[] entries = Array.Empty<Entry>();
        private int batches;
        private bool observing;
        private volatile bool forgetUnits;

        internal UnitPictureService(ILordVariantWorld world,
            Func<ILordVariantWorld, string, string, Action<string>, UnitPictureSheet> load)
        {
            this.world = world;
            this.load = load;
            units = new LordVariantUnitBindings(ForgetUnits);
        }

        internal LordVariantUnitBindings Units => units;

        // Mission boundaries can arrive off the Unity thread; the bindings are cleared on their next use.
        private void ForgetUnits()
        {
            if (!forgetUnits) return;
            forgetUnits = false;
            units.Clear();
        }

        internal bool TryRegisterFolder(string owner, string id, string folder, UnitPictureSelector selector, out string reason)
        {
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id))
            { reason = "An owner GUID and a registration ID are required."; return false; }
            if (selector == null) { reason = "A selector is required."; return false; }
            if (world is LordVariantGameWorld && !UnityMainThreadDispatch.IsMainThread)
            { reason = "Register unit pictures on Unity."; return false; }
            foreach (Entry entry in entries)
                if (entry.Owner == owner && entry.Id == id) { reason = "\"" + id + "\" is already registered."; return false; }
            if (string.IsNullOrWhiteSpace(folder) || !RuntimeDirectory.Exists(folder)) { reason = "Folder not found: " + folder; return false; }
            IReadOnlyDictionary<string, int> groups = world.GroupFiles();
            if (groups == null || groups.Count == 0)
            { reason = "The Script Extender's graphics group names are unavailable."; return false; }
            if (!TryObserve(out reason)) return false;

            var notes = new List<string>();
            var sheets = new Dictionary<int, UnitPictureSheet>();
            string[] folders = RuntimeDirectory.GetDirectories(folder);
            Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            foreach (string path in folders)
            {
                string group = Path.GetFileName(path);
                if (!groups.TryGetValue(group, out int file) || !world.IsUnitFile(file))
                { notes.Add(group + ": no unit graphics group of this name"); continue; }
                if (sheets.ContainsKey(file)) { notes.Add(group + ": another folder already supplies this sprite file"); continue; }
                try
                {
                    UnitPictureSheet sheet = load(world, path, group, note => notes.Add(group + ": " + note));
                    if (sheet != null) sheets.Add(file, sheet);
                }
                catch (Exception error) { notes.Add(group + ": " + error.Message); }
            }
            string problems = string.Join("; ", notes.ToArray());
            if (sheets.Count == 0) { reason = "No unit pictures loaded. " + problems; return false; }

            // One paint registration per file serves every entry.
            var added = new List<int>();
            foreach (int file in sheets.Keys) if (!painted.Contains(file)) added.Add(file);
            if (added.Count != 0)
            {
                if (!world.RegisterBodySprite("unit-pictures-" + batches, OnBody, UnitPictures.PaintOrder, added.ToArray(), out reason))
                    return false;
                batches++;
                painted.UnionWith(added);
            }
            var all = new Entry[entries.Length + 1];
            entries.CopyTo(all, 0);
            all[entries.Length] = new Entry { Owner = owner, Id = id, Selector = selector, Sheets = sheets };
            entries = all;
            if (problems.Length != 0) world.Warn("UnitPictures " + owner + "/" + id + ": " + problems);
            reason = string.Empty;
            return true;
        }

        private bool TryObserve(out string reason)
        {
            reason = string.Empty;
            if (observing) return true;
            string failure = world.ObserveUnitVisuals(units) ?? world.ObserveMissions(() => forgetUnits = true);
            if (failure != null) { reason = "Unit visuals cannot be observed: " + failure; return false; }
            observing = true;
            return true;
        }

        internal void OnBody(ref BodySpritePaint paint)
        {
            if (paint.IsClaimed || paint.Layer.IsActive) return;
            ForgetUnits();
            if (!units.TryGet(paint.Renderer, out int unitId)) return;
            var picture = new UnitPicture(unitId, paint.File, paint.Image);
            foreach (Entry entry in entries)
            {
                if (entry.Failed || !entry.Sheets.TryGetValue(paint.File, out UnitPictureSheet sheet)) continue;
                int frame;
                try { frame = entry.Selector(in picture); }
                catch (Exception error)
                {
                    // One report, then the game's pictures: a broken selector would otherwise fail on every image.
                    entry.Failed = true;
                    world.Warn("UnitPictures " + entry.Owner + "/" + entry.Id + " stopped after an error: " + error);
                    continue;
                }
                if (frame <= 0 || !sheet.Sprites.TryGetValue(frame, out Sprite sprite)) continue;
                if (!paint.TryClaim()) return;
                world.SetSprite(paint.Renderer, sprite);
                world.SetMaterial(paint.Renderer, sheet.Materials[Math.Min(LordGraphicVariantService.ChopIndex(paint.ChopFeet), sheet.Materials.Length - 1)]);
                return;
            }
        }

        private static UnitPictureSheet LoadSheet(ILordVariantWorld world, string folder, string group, Action<string> note)
        {
            string json = Path.Combine(folder, "atlas.json");
            string atlas = PictureIn(folder, "atlas"), maskPath = PictureIn(folder, "atlas_m");
            if (!RuntimeFile.Exists(json) || atlas == null || maskPath == null)
            { note("atlas.json, atlas.png and the team-colour mask atlas_m.png are required"); return null; }
            IReadOnlyList<LordVariantFrame> frames = LordVariantManifest.ReadAtlas(RuntimeFile.ReadAllText(json), group, note);
            IReadOnlyDictionary<string, Sprite> cut = LordVariantAtlas.Load(atlas, frames, out Texture2D texture);
            if (cut.Count == 0) { note("no usable frame in " + Path.GetFileName(atlas)); return null; }
            Texture2D mask = LordVariantAtlas.LoadTexture(maskPath);
            string problem = null;
            Material[] materials = null;
            if (mask == null || mask.width != texture.width || mask.height != texture.height)
                problem = Path.GetFileName(maskPath) + " must be readable and as large as the atlas";
            else materials = world.BuildTeamMaterials(mask, out problem);
            if (materials == null)
            {
                foreach (Sprite sprite in cut.Values) UnityEngine.Object.Destroy(sprite);
                UnityEngine.Object.Destroy(texture);
                if (mask != null) UnityEngine.Object.Destroy(mask);
                note(problem);
                return null;
            }
            var sprites = new Dictionary<int, Sprite>();
            foreach (LordVariantFrame frame in frames)
                if (frame.VanillaImage > 0 && cut.TryGetValue(frame.SlotName, out Sprite sprite)) sprites[frame.VanillaImage] = sprite;
            if (sprites.Count < frames.Count) note((frames.Count - sprites.Count) + " frame(s) outside the atlas, repeated or numbered below 1");
            return new UnitPictureSheet(sprites, materials);
        }

        private static string PictureIn(string folder, string name)
        {
            foreach (string extension in new[] { ".dds", ".png" })
            {
                string path = Path.Combine(folder, name + extension);
                if (RuntimeFile.Exists(path)) return path;
            }
            return null;
        }
    }
}
