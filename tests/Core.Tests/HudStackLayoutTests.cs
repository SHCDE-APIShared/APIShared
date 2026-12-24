using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    [TestClass]
    public sealed class HudStackLayoutTests
    {
        private static HudSlot Open(long time, float height, bool pending = false) =>
            new HudSlot { Opened = time, Height = height, Width = 60, Eligible = true, Pending = pending };

        [TestMethod]
        public void OnlyPanelsAlongsideButtonsNeedAGutter()
        {
            var bottom = Open(1, 64);
            var top = Open(2, 32);
            var slots = new List<HudSlot> { bottom, top };
            HudStackLayout.Arrange(slots, 100, 110, 68);
            Assert.AreEqual(40f, bottom.Left);
            Assert.AreEqual(0f, top.Left);
            HudStackLayout.Arrange(slots, 100, 110, 102);
            Assert.AreEqual(40f, top.Left);
            HudStackLayout.Arrange(slots, 100, 110, 0);
            Assert.AreEqual(0f, bottom.Left);
            bottom.Close();
            top.Resize(100, 32);
            HudStackLayout.Arrange(slots, 100, 110, 68);
            Assert.IsTrue(top.Visible);
            Assert.AreEqual(0f, top.Left);
            Assert.AreEqual(72f, top.Bottom);
        }

        [TestMethod]
        public void PositionIsIndependentOfOpeningOrderAndRejectionPreservesOccupants()
        {
            var top = Open(1, 25);
            var bottom = Open(2, 60);
            var middle = Open(3, 10, true);
            var slots = new List<HudSlot> { bottom, middle, top };
            HudStackLayout.Arrange(slots, 60, 102);
            Assert.IsTrue(middle.Rejected);
            Assert.IsTrue(top.Visible && bottom.Visible);
            Assert.AreEqual(64f, top.Bottom);
            middle.Close();
            HudStackLayout.Arrange(slots, 60, 103);
            Assert.IsFalse(middle.Visible);
            middle.Opened = 4;
            middle.Pending = true;
            HudStackLayout.Arrange(slots, 60, 103);
            Assert.AreEqual(0f, bottom.Bottom);
            Assert.AreEqual(64f, middle.Bottom);
            Assert.AreEqual(78f, top.Bottom);
            Assert.IsTrue(middle.Visible);
        }

        [TestMethod]
        public void GrowthSuspendsTheGrowingPanelAndResizeSuspendsNewestFirst()
        {
            var old = Open(1, 40);
            var recent = Open(2, 40);
            var slots = new List<HudSlot> { recent, old };
            HudStackLayout.Arrange(slots, 80, 84);
            old.Resize(60, 41);
            HudStackLayout.Arrange(slots, 80, 84);
            Assert.IsTrue(recent.Visible && !old.Visible && !old.Rejected);
            HudStackLayout.Arrange(slots, 80, 85);
            Assert.IsTrue(recent.Visible && old.Visible);
            HudStackLayout.Arrange(slots, 80, 84);
            Assert.IsTrue(!recent.Visible && old.Visible);
            HudStackLayout.Arrange(slots, 80, 85);
            Assert.IsTrue(recent.Visible && old.Visible);
            Assert.AreEqual(44f, old.Bottom);
        }

        [TestMethod]
        public void EmptyAndDisabledPanelsReserveNoGapAndCanReturn()
        {
            var empty = Open(1, 0);
            var other = Open(2, 50);
            var slots = new List<HudSlot> { empty, other };
            HudStackLayout.Arrange(slots, 60, 50);
            Assert.IsTrue(other.Visible && !empty.Visible);
            empty.Resize(60, 20);
            HudStackLayout.Arrange(slots, 60, 50);
            Assert.IsTrue(other.Visible && !empty.Visible && !empty.Rejected);
            other.Eligible = false;
            HudStackLayout.Arrange(slots, 60, 50);
            Assert.IsTrue(empty.Visible && !other.Visible);
            empty.Close();
            other.Eligible = true;
            HudStackLayout.Arrange(slots, 60, 50);
            Assert.AreEqual(0f, other.Bottom);
            Assert.IsTrue(other.Visible);
        }
    }
}
