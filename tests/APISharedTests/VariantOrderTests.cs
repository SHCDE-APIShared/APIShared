using System;
using APIShared;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;

namespace APISharedTests
{
    [TestClass]
    public sealed class VariantOrderTests
    {
        [TestMethod]
        public void QuotesSeparateCarriersAndRestoreIntentOnFailure()
        {
            var order = new VariantOrder("test.a", "Archer", false, (int)eChimps.CHIMP_TYPE_KNIGHT);
            var other = new VariantOrder("test.a", "archer", false, order.NativeType);
            Assert.IsFalse(StringComparer.OrdinalIgnoreCase.Equals(order.Key, other.Key));
            Assert.IsTrue(VariantOrders.TryRegister("test.variants.a", (o, p, q) =>
            {
                if (o != order) return;
                q.LimitTo(4);
                q.AddCost(eGoods.STORED_GOLD, 2);
            }));
            Assert.IsTrue(VariantOrders.TryRegister("test.variants.b", (o, p, q) =>
            {
                if (o != order) return;
                q.LimitTo(p == 1 ? 2 : 0);
                q.AddCost(eGoods.STORED_GOLD, 3);
            }));
            Assert.IsTrue(VariantOrders.TryQuote(other, 1, out var neutral));
            Assert.AreEqual(int.MaxValue, neutral.Remaining);
            Assert.AreEqual(0, neutral.ExtraCosts.Count);
            Assert.IsFalse(VariantOrders.TryPurchase(order, 2, q => true));
            try
            {
                VariantOrders.TryPurchase(order, 1, q =>
                {
                    Assert.AreEqual(2, q.Remaining);
                    Assert.AreEqual(5, q.ExtraCosts[eGoods.STORED_GOLD]);
                    Assert.AreSame(order, VariantOrders.Current(1));
                    Assert.IsNull(VariantOrders.Current(2));
                    Assert.IsFalse(VariantOrders.TryPurchase(other, 1, ignored => true));
                    throw new InvalidOperationException("test");
                });
                Assert.Fail();
            }
            catch (InvalidOperationException e) { Assert.AreEqual("test", e.Message); }
            Assert.IsNull(VariantOrders.Current(1));
        }
    }
}
