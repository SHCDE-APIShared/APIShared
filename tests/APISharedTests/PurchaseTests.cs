using System;
using APIShared.Costs;
using APIShared.Goods;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;

namespace APISharedTests
{
    [TestClass]
    public sealed class PurchaseTests
    {
        [TestMethod]
        public void ProcurementCooldownIsSharedPerPlayerAndExpiresAtTenMinutes()
        {
            var window = new AiProcurement.NoticeWindow();
            long interval = System.Diagnostics.Stopwatch.Frequency * 600L;
            Assert.IsFalse(window.Allow(1, 0, 0));
            Assert.IsFalse(window.Allow(1, 9, 0));
            Assert.IsTrue(window.Allow(1, 1, 0));
            Assert.IsFalse(window.Allow(1, 1, 0));
            Assert.IsTrue(window.Allow(1, 8, 1));
            for (int i = 1; i < 600; i++)
                Assert.IsFalse(window.Allow(1, 1, i * System.Diagnostics.Stopwatch.Frequency));
            Assert.IsFalse(window.Allow(1, 1, interval - 1));
            Assert.IsTrue(window.Allow(1, 1, interval));
            Assert.IsFalse(window.Allow(1, 8, interval));
            Assert.IsTrue(window.Allow(1, 8, interval + 1));
            Assert.IsFalse(window.Allow(1, 1, 2 * interval - 1));
            Assert.IsTrue(window.Allow(1, 1, 2 * interval));
            Assert.IsTrue(window.Allow(2, 1, 2 * interval));
        }

        [TestMethod]
        public void ProcurementUsesStockFirstAndLeavesTheFullReceipt()
        {
            var price = new PurchasePrice(2, true, default, default, null) { Customized = true };
            foreach (var g in APIShared.Buildings.HumanConstructionGoods.All)
                price.Lines.Add(g.ToString(), 5);
            int Count(string key) => key == nameof(eGoods.STORED_GOLD) ? 5 : 2;
            long Cost(string key, int n) => n * 4L;
            int expected = (price.Lines.Count - 1) * 12;
            Assert.IsFalse(AiProcurement.Plan(price, expected - 1, Count, Cost, out var none, out int debit));
            Assert.IsNull(none);
            Assert.AreEqual(0, debit);
            Assert.IsTrue(AiProcurement.Plan(price, expected, Count, Cost, out var due, out debit));
            Assert.AreEqual(expected, debit);
            Assert.AreEqual(price.Lines.Count, due.Lines.Count);
            foreach (var key in price.Lines.Keys)
            {
                Assert.AreEqual(Count(key), due.Get(key));
                Assert.AreEqual(5, price.Get(key));
            }
            Assert.IsFalse(AiProcurement.Plan(price, int.MaxValue, _ => 0, Cost, out _, out _));
            Assert.IsFalse(AiProcurement.Plan(price, int.MaxValue, Count, (_, n) => long.MaxValue, out _, out _));
        }

        [TestMethod]
        public void ProcurementSkipsStorageAndRejectsClosedOffers()
        {
            var price = new PurchasePrice(2, true, default, default, null) { Customized = true };
            price.Lines.Add("mod/test/cloth", 4);
            Assert.IsFalse(AiProcurement.Plan(price, 100, _ => 0, (_, n) => -1, out _, out _));
            Assert.IsTrue(AiProcurement.Plan(price, 20, _ => 0, (_, n) => n * 5, out var due, out int debit));
            Assert.AreEqual(20, debit);
            Assert.AreEqual(0, due.Lines.Count);
            price.Customized = false;
            Assert.IsFalse(AiProcurement.Plan(price, 100, _ => 0, (_, n) => n, out _, out _));
            Assert.IsFalse(AiProcurement.TryOffer(default, _ => 1));
            var id = new CustomGoodId("test.ai.supply", "silk");
            Assert.IsFalse(AiProcurement.TryOffer(id, null));
            Assert.IsTrue(AiProcurement.TryOffer(id, _ => 3));
            Assert.IsFalse(AiProcurement.TryOffer(id, _ => 4));
        }

        [TestMethod]
        public void AutomaticGoodsLeaveOwnerSequenceAndPrivateLedgersAlone()
        {
            var inv = new CustomGoodsInventory();
            var provider = inv.ForOwner("test.fabric/auto");
            Assert.IsTrue(provider.TryRegister("linen:raw", 20, out var id, out _));
            var key = PurchaseCosts.KeyOf(id);
            Assert.AreEqual("mod/test.fabric%2Fauto/linen%3Araw", key);
            Assert.AreEqual(GoodsTransactionStatus.Applied, provider.Apply(1, new[] { new GoodsChange(id, 1, 8) }));
            var good = PurchaseCosts.Find(key);
            Assert.AreEqual(8, good.Available(1));
            Assert.IsTrue(good.Take(1, 3, out var hold));
            Assert.AreEqual(5, good.Available(1));
            Assert.IsTrue(hold(false));
            Assert.AreEqual(8, good.Available(1));
            Assert.IsTrue(good.Take(1, 3, out hold));
            Assert.IsTrue(hold(true));
            Assert.IsTrue(good.Return(1, 2));
            Assert.AreEqual(7, good.Available(1));
            Assert.AreEqual(1L, provider.LastAcceptedSequence);
            Assert.AreEqual(GoodsTransactionStatus.Applied, provider.Apply(2, new[] { new GoodsChange(id, 1, 1) }));
            var hidden = CustomGoodsInventory.PrivateLedger().ForOwner(id.OwnerGuid);
            Assert.IsTrue(hidden.TryRegister(id.LocalId, 20, out _, out _));
            Assert.AreEqual(8, PurchaseCosts.Find(key).Available(1));
            var next = new CustomGoodsInventory().ForOwner(id.OwnerGuid);
            Assert.IsTrue(next.TryRegister(id.LocalId, 20, out _, out _));
            Assert.AreEqual(0, PurchaseCosts.Find(key).Available(1));
            GC.KeepAlive(next);
            GC.KeepAlive(inv);
        }

        [TestMethod]
        public void TwoOwnersReserveReleaseAndCommitOnlyOnce()
        {
            var price = new PurchasePrice(1, false, default, eChimps.CHIMP_TYPE_ARCHER, null) { Open = true };
            PurchaseGood Offer(string owner, int count)
            {
                var client = new CustomGoodsInventory().ForOwner(owner);
                Assert.IsTrue(client.TryRegister("canvas", 100, out var id, out string why), why);
                Assert.AreEqual(GoodsTransactionStatus.Applied, client.Apply(1, new[] { new GoodsChange(id,1,count) }));
                Assert.IsTrue(PurchaseCosts.TryOffer(client, id, "Canvas", out var item));
                Assert.IsFalse(PurchaseCosts.TryOffer(client, id, "Again", out _));
                return item;
            }
            Assert.ThrowsExactly<ArgumentException>(() => price.Set("mod/" + new string('a', 597), 1));
            Assert.ThrowsExactly<ArgumentException>(() => price.Set(nameof(eGoods.STORED_GOLD), 2));
            var a = Offer("test.canvas.a", 7);
            var b = Offer("test.canvas.b", 4);
            Assert.AreNotEqual(a.Key, b.Key);
            price.Set(a.Key, 3);
            price.Set(b.Key, 2);
            Assert.AreEqual(2, price.Maximum());
            var first = new PurchasePayment(price);
            Assert.IsTrue(first.Reserve());
            Assert.AreEqual(1, price.Maximum());
            first.Finish(false);
            first.Finish(true);
            Assert.AreEqual(7, a.Available(1));
            Assert.AreEqual(4, b.Available(1));
            var second = new PurchasePayment(price);
            Assert.IsTrue(second.Reserve());
            second.Finish(true);
            second.Finish(true);
            Assert.AreEqual(4, a.Available(1));
            Assert.AreEqual(2, b.Available(1));
            price.Set("mod/missing/foo", 2);
            Assert.IsFalse(new PurchasePayment(price).Reserve());
            Assert.AreEqual(4, a.Available(1));
            price.Set("mod/missing/foo", 0);
            Assert.AreEqual(1, price.Maximum());
        }
    }
}
