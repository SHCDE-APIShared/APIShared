using System;
using System.Collections.Generic;
using APIShared.Buildings;
using APIShared.Goods;
using SHCDESE.Interop;

namespace APIShared.Costs
{
    // One transaction per native call, never per menu gesture. Native construction
    // debits its five row fields itself. All other goods are held before entry.
    internal sealed class PurchasePayment
    {
        internal readonly PurchasePrice Price;
        private readonly List<Func<bool, bool>> holds = new List<Func<bool, bool>>();
        private readonly Dictionary<eGoods,int> undo = new Dictionary<eGoods,int>();
        private bool booked, finished;

        internal PurchasePrice Due { get; private set; }
        internal PurchasePayment(PurchasePrice price) { Price = Due = price; }

        internal bool Reserve()
        {
            var materials = new Dictionary<eGoods,int>();
            try
            {
                if (Price.Maximum() == 0)
                {
                    if (!Price.IsAI || !AiProcurement.Enabled ||
                        !AiProcurement.TryReserve(Price, out var due, out var release)) return false;
                    holds.Add(release);
                    Due = due;
                }
                foreach (var line in Due.Lines)
                {
                    if (PurchaseCosts.Native.TryGetValue(line.Key, out var g))
                    {
                        if (Price.Building.SupportsVanillaCosts && Price.Row.GetAmount(g) != 0) continue;
                        materials.Add(g, line.Value);
                        undo.Add(g, -line.Value);
                    }
                    else
                    {
                        var offered = PurchaseCosts.Find(line.Key);
                        if (offered == null || !offered.Take(Price.Player, line.Value, out var hold)) return false;
                        holds.Add(hold);
                    }
                }
                booked = materials.Count == 0 || HumanConstructionRuntime.Book(Price.Player, materials);
                return booked;
            }
            finally { if (!booked) Finish(false); }
        }

        internal void Finish(bool success)
        {
            if (finished) return;
            finished = true;
            foreach (var hold in holds)
            {
                if (!hold(success))
                    Health.HealthRuntime.Report("purchase reservation", new InvalidOperationException("Failed to settle purchase."));
            }
            if (!success && booked && undo.Count > 0 && !HumanConstructionRuntime.Book(Price.Player, undo))
                Health.HealthRuntime.Report("purchase rollback", new InvalidOperationException("Native goods restoration failed."));
        }
    }
}
