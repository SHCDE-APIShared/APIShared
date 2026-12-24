using ExtendedData;
using ExtendedData.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Linq;

namespace APISharedTests
{
    [TestClass]
    public sealed class TrailPublicationTests
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "Trail-" + Guid.NewGuid().ToString("N"));

        [TestInitialize]
        public void Create() => Directory.CreateDirectory(root);

        [TestCleanup]
        public void Cleanup() => Directory.Delete(root, true);

        private string CreateCoopPackage(string parent)
        {
            string package = Path.Combine(root, parent, "Example");
            string missions = Directory.CreateDirectory(Path.Combine(package, "CoopMissions")).FullName;
            string mission = Path.Combine(missions, "01.coopmission.json");
            MissionLoader.WriteAtomic(mission, new CoopMissionDefinition
            {
                SchemaVersion = MissionLoader.CurrentSchemaVersion,
                DisplayName = "Mission",
                Map = new MapReference { Source = "builtIn", Name = "Example" },
                Settings = new CoopSettings { MultiplayerSetup = new MultiplayerSetupSettings
                {
                    BuildingsAvailable = new int[13], GoodsAvailable = new int[25], TroopsAvailable = new int[32]
                } },
                Players =
                {
                    new PlayerDefinition { KeepPosition = 1, Colour = 1 },
                    new PlayerDefinition { KeepPosition = 2, Colour = 2 }
                }
            });
            CoopTrailPackageManifestJson.WriteAtomic(Path.Combine(package, "cooptrail.json"), new CoopTrailPackageManifest
            {
                SchemaVersion = CoopTrailPackageManifestJson.CurrentSchemaVersion,
                PackageId = "81a23318-1979-4ebe-99e9-16a4726e90bd", DisplayName = "Example", MissionCount = 1,
                ContentFingerprint = CoopTrailPackageFingerprint.Compute(package, new[] { mission })
            });
            return package;
        }

        [TestMethod]
        public void MakerPrefersFirstEditableReplicaAndStillChecksItsContents()
        {
            string local = CreateCoopPackage("local"), subscribed = CreateCoopPackage("subscribed");
            string[] roots = { Path.GetDirectoryName(local), Path.GetDirectoryName(subscribed) };
            var catalog = new CoopTrailMakerSources();
            string selected = Path.Combine(subscribed, "TrailMakerSource");
            Directory.CreateDirectory(selected);
            WriteMission(Path.Combine(selected, "Trail_Mission_1.trail"), 1);
            var source = catalog.Discover(roots, roots[0]).Single();
            Assert.AreEqual(subscribed, source.PackageRoot);
            bool confirmed = false;
            CoopTrailMakerSources.RequestImport(source.PackageRoot, () => confirmed = true, ex => Assert.Fail(ex.Message));
            Assert.IsTrue(confirmed);
            WriteMission(Path.Combine(local, "Trail_Mission_1.trail"), 2);
            Assert.AreEqual(local, catalog.Discover(roots, roots[0]).Single().PackageRoot);
        }

        [TestMethod]
        public void CoopUploadLeavesOldExportBackupsAndSupersededRootMediaLocal()
        {
            string package = CreateCoopPackage("local");
            Directory.CreateDirectory(Path.Combine(package, "TrailMakerSource"));
            string obsolete = ".CoopMissions.old-" + Guid.NewGuid().ToString("N");
            foreach (string dir in new[] { obsolete, "LordMedia", "CoopMissions/LordMedia" })
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(package, dir)).FullName, "image.png"), "data");
            File.WriteAllText(Path.Combine(package, "lordmedia.enabled"), "enabled");
            File.WriteAllText(Path.Combine(package, obsolete, "01.lordrequirements.json"), "{}");
            string destination = Path.Combine(root, "upload");
            CoopWorkshopPackageStaging.Stage(CoopTrailPackageCatalog.Load(package), destination, "Example.data", true, out _);
            Assert.IsTrue(APIShared.Internal.WorkshopUploadStaging.TryStageTrailJsonFiles(
                package, destination, out _, out string error, requirementsOnly: true), error);
            Assert.IsFalse(Directory.Exists(Path.Combine(destination, obsolete)));
            Assert.IsFalse(Directory.Exists(Path.Combine(destination, "LordMedia")));
            Assert.IsFalse(File.Exists(Path.Combine(destination, "lordmedia.enabled")));
            Assert.IsTrue(File.Exists(Path.Combine(destination, "CoopMissions/LordMedia/image.png")));
            Assert.IsTrue(File.Exists(Path.Combine(package, obsolete, "image.png")));
        }

        [TestMethod]
        public void LegacyMakerStillShipsRootMediaAndRealSettingsWhenRequested()
        {
            string package = CreateCoopPackage("legacy");
            WriteMission(Path.Combine(package, "Trail_Mission_1.trail"), 1);
            string image = Path.Combine("LordMedia", "image.png");
            Directory.CreateDirectory(Path.Combine(package, "LordMedia"));
            File.WriteAllText(Path.Combine(package, image), "legacy");
            string sidecar = Path.Combine("CoopMissions", "01.modtrail.json");
            ModSettingsJson.WriteAtomic(Path.Combine(package, sidecar), ModSettingsDefinition.CreateModDefaults());
            var manifest = CoopTrailPackageManifestJson.Read(Path.Combine(package, "cooptrail.json"));
            manifest.ContentFingerprint = CoopTrailPackageFingerprint.Compute(package,
                Directory.GetFiles(Path.Combine(package, "CoopMissions")));
            CoopTrailPackageManifestJson.WriteAtomic(Path.Combine(package, "cooptrail.json"), manifest);
            foreach (bool include in new[] { true, false })
            {
                string destination = Path.Combine(root, include ? "included" : "excluded");
                var staged = CoopWorkshopPackageStaging.Stage(CoopTrailPackageCatalog.Load(package), destination,
                    "Example.data", include, out int copied);
                Assert.AreEqual(include ? 1 : 0, copied);
                Assert.AreEqual(include, staged.Missions.Single().ModSettingsPath != null);
                Assert.AreEqual("legacy", File.ReadAllText(Path.Combine(destination, image)));
            }
        }

        // Synthetic SCDE container with one restart byte and a one-byte native payload.
        private static void WriteMission(string path, byte version)
        {
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(-2);
                for (int i = 0; i < 5; i++) writer.Write(0);
                writer.Write(4);
                writer.Write(0);
                writer.Write(1);
                writer.Write(version);
                writer.Write(0);
                writer.Write(4036);
                writer.Write(1);
                writer.Write(new byte[4036 - 8]);
                writer.Write(version);
            }
        }

        [TestMethod]
        public void LockedSettingsRollBackBothReplacementAndRemovalAndAllowRetry()
        {
            string target = Path.Combine(root, "Trail_Mission_1.trail");
            string lords = TrailLordRequirements.SidecarPath(target);
            string settings = MissionLoader.GetTrailModSettingsPath(target);
            var document = ModSettingsDefinition.CreateModDefaults();
            TrailAuthoringSetup.SaveMakerMission(target, path => WriteMission(path, 1), null, document);
            var before = Directory.GetFiles(root).ToDictionary(path => path, File.ReadAllBytes);
            Assert.AreEqual(3, before.Count);
            document.Mods["Test"] = new ModSettingsEntry { PlayerSettings = new[] { "Speed" } };
            foreach (var choice in new[] { document, null })
            {
                using (File.OpenRead(settings))
                    Assert.Throws<IOException>(() =>
                        TrailAuthoringSetup.SaveMakerMission(target, path => WriteMission(path, 2), null, choice));
                CollectionAssert.AreEquivalent(before.Keys.ToArray(), Directory.GetFiles(root));
                foreach (var item in before) CollectionAssert.AreEqual(item.Value, File.ReadAllBytes(item.Key));
            }
            TrailAuthoringSetup.SaveMakerMission(target, path => WriteMission(path, 2), null, document);
            Assert.AreEqual(2, (int)File.ReadAllBytes(target).Last());
            Assert.IsNotNull(TrailLordRequirements.Read(target));
            Assert.IsTrue(ModSettingsJson.Read(settings).Mods.ContainsKey("Test"));
            TrailAuthoringSetup.SaveMakerMission(target, path => WriteMission(path, 3), null, null);
            Assert.IsTrue(File.Exists(lords));
            Assert.IsFalse(File.Exists(settings));
        }

        [TestMethod]
        public void MediaFailureRestoresWholeExportAndRetryRemovesOnlyObsoleteFiles()
        {
            string stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
            string[] names = { "Trail_Mission_1.trail", "Trail_Mission_1.modtrail.json",
                "Trail_Mission_1.lordrequirements.json", "lordmedia.enabled", "notes.txt" };
            foreach (string name in names) File.WriteAllText(Path.Combine(root, name), "old");
            foreach (string name in new[] { names[0], names[2] }) File.WriteAllText(Path.Combine(stage, name), "new");
            Assert.Throws<IOException>(() => TrailAuthoringSetup.PublishExportCopies(stage, root,
                () => throw new IOException("Media changed")));
            foreach (string name in names) Assert.AreEqual("old", File.ReadAllText(Path.Combine(root, name)));
            TrailAuthoringSetup.PublishExportCopies(stage, root, () => { });
            CollectionAssert.AreEquivalent(new[] { names[0], names[2], names[4] },
                Directory.GetFiles(root).Select(Path.GetFileName).ToArray());
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(root, names[4])));
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(root, names[2])));
        }
    }
}
