using System;
using System.Collections.Generic;
using System.IO;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UnityEngine;
using FakeWorld = APISharedTests.LordGraphicVariantServiceTests.FakeWorld;

namespace APISharedTests
{
    [TestClass]
    public sealed class UnitPictureServiceTests
    {
        private const int Swordsman = 21, Monk = 22;
        private string folder;

        [TestInitialize]
        public void CreateFolders()
        {
            folder = Path.Combine(Path.GetTempPath(), "UnitPictures-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(folder, "body_sword"));
            Directory.CreateDirectory(Path.Combine(folder, "notes"));
        }

        [TestCleanup]
        public void RemoveFolders() => Directory.Delete(folder, true);

        private static FakeWorld NewWorld()
        {
            var world = new FakeWorld { Body = new PaintRegistry<BodySpritePaint>("fixture", () => null) };
            world.Groups["body_sword"] = Swordsman;
            world.Groups["body_monk"] = Monk;
            world.UnitFiles.Add(Swordsman);
            world.UnitFiles.Add(Monk);
            return world;
        }

        private static UnitPictureService NewService(FakeWorld world, Sprite sprite, int frame = 5) =>
            new UnitPictureService(world, (w, path, group, note) =>
                new UnitPictureSheet(new Dictionary<int, Sprite> { [frame] = sprite }, world.Materials));

        private static Sprite NewSprite() => LordGraphicVariantServiceTests.Fake<Sprite>();

        private static BodySpritePaint Paint(FakeWorld world, SpriteRenderer renderer, int file, int image, int chop = 0)
        {
            var entries = world.Body.ForFile(file);
            var paint = new BodySpritePaint(renderer, file, image, 1, false, chop, 0, entries);
            world.Body.Notify(entries, ref paint);
            return paint;
        }

        [TestMethod]
        public void SelectorDecidesPerUnitAndImage()
        {
            FakeWorld world = NewWorld();
            Sprite own = NewSprite();
            UnitPictureService service = NewService(world, own);
            Assert.IsTrue(service.TryRegisterFolder("mod", "climb", folder,
                (in UnitPicture p) => p.UnitId == 7 && p.File == Swordsman && p.Image == 40 ? 5 : 0, out string reason), reason);
            Assert.AreEqual(1, world.Warnings.Count, "The unrelated folder is reported.");

            SpriteRenderer climbing = world.RendererOf(1), walking = world.RendererOf(2), unbound = world.RendererOf(3);
            world.Bindings.Bind(climbing, 7);
            world.Bindings.Bind(walking, 8);
            Assert.IsTrue(Paint(world, climbing, Swordsman, 40, chop: 24).IsClaimed);
            Assert.AreSame(own, world.SpriteOf(climbing));
            Assert.AreSame(world.Materials[6], world.MaterialOf(climbing));
            Assert.IsFalse(Paint(world, climbing, Swordsman, 41).IsClaimed);
            Assert.IsFalse(Paint(world, walking, Swordsman, 40).IsClaimed);
            Assert.IsFalse(Paint(world, unbound, Swordsman, 40).IsClaimed);
            Assert.IsNull(world.SpriteOf(walking));
            Assert.AreEqual(0, world.Body.ForFile(Monk)?.Length ?? 0, "Files without own pictures cost nothing.");

            // Unit IDs are reused in the next mission.
            world.Boundary();
            Assert.IsFalse(Paint(world, climbing, Swordsman, 40).IsClaimed);
        }

        [TestMethod]
        public void MissingFramesAndBrokenSelectorsKeepTheGamePicture()
        {
            FakeWorld world = NewWorld();
            Sprite own = NewSprite();
            UnitPictureService service = NewService(world, own);
            int calls = 0;
            Assert.IsTrue(service.TryRegisterFolder("mod", "broken", folder,
                (in UnitPicture p) => { calls++; throw new InvalidOperationException("selector"); }, out string reason), reason);
            Assert.IsTrue(service.TryRegisterFolder("mod", "missing", folder, (in UnitPicture p) => 6, out reason), reason);
            SpriteRenderer renderer = world.RendererOf(1);
            world.Bindings.Bind(renderer, 7);
            Assert.IsFalse(Paint(world, renderer, Swordsman, 1).IsClaimed);
            Assert.IsNull(world.SpriteOf(renderer));

            // A later registration still draws, and the broken one is not asked again.
            Assert.IsTrue(service.TryRegisterFolder("other", "missing", folder, (in UnitPicture p) => 5, out reason), reason);
            Assert.IsTrue(Paint(world, renderer, Swordsman, 1).IsClaimed);
            Assert.AreSame(own, world.SpriteOf(renderer));
            Assert.AreEqual(1, calls);
            Assert.AreEqual(1, world.MissionObservers);
        }

        [TestMethod]
        public void InvalidRegistrationsAreRefused()
        {
            FakeWorld world = NewWorld();
            UnitPictureService service = NewService(world, NewSprite());
            UnitPictureSelector selector = (in UnitPicture p) => 1;
            Assert.IsFalse(service.TryRegisterFolder("", "a", folder, selector, out _));
            Assert.IsFalse(service.TryRegisterFolder("mod", "a", folder, null, out _));
            Assert.IsFalse(service.TryRegisterFolder("mod", "a", Path.Combine(folder, "absent"), selector, out _));
            Assert.IsFalse(service.TryRegisterFolder("mod", "a", Path.Combine(folder, "notes"), selector, out _));
            Assert.IsTrue(service.TryRegisterFolder("mod", "a", folder, selector, out string reason), reason);
            Assert.IsFalse(service.TryRegisterFolder("mod", "a", folder, selector, out _));

            var failing = new UnitPictureService(NewWorld(), (w, path, group, note) => throw new IOException("locked"));
            Assert.IsFalse(failing.TryRegisterFolder("mod", "a", folder, selector, out reason));
            StringAssert.Contains(reason, "locked");
        }
    }
}
