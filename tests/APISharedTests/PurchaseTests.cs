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
        public void ProcurementOnlyFillsMissingTradableQuantities()
        {
            foreach (var g in APIShared.Buildings.HumanConstructionGoods.All)
            {
                Assert.AreEqual(g == eGoods.STORED_GOLD ? 0 : 3, AiProcurement.Request(g, 5, 2, 0));
                Assert.AreEqual(0, AiProcurement.Request(g, 5, 2, 1));
                Assert.AreEqual(0, AiProcurement.Request(g, 5, 5, 0));
                Assert.AreEqual(0, AiProcurement.Request(g, 5, -1, 0));
            }
            Assert.AreEqual(0, AiProcurement.Request(eGoods.STORED_NULL, 3, 0, 0));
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
