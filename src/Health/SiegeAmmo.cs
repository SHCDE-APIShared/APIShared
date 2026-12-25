using System;
using System.Collections.Generic;
using SHCDESE.API;
using SHCDESE.GameGlobals;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Modifiers
{
    /// <summary>Simulation-thread package quotes for stone-throwing siege engines.</summary>
    public static unsafe class SiegeAmmo
    {
        /// <summary>Simulation notification immediately before an adapted AI stone request.
        /// Arguments are payer, unit slot, requested stone and automatic origin. Observers
        /// may track provenance but must not mutate the game or reenter reload.</summary>
        public static event Action<int, int, int, bool> RequestingStone;

        internal static bool Active
        {
            get
            {
                var session = GameEffects.Current;
                return session != null && (session.Has(EffectCatalog.SiegeAmmoCost) || session.Has(EffectCatalog.SiegeAmmoAmount));
            }
        }

        private static bool Engine(int player, int id, out GameUnit* unit) =>
            UnitAccess.TryGetById(id, out unit, out _) && UnitAccess.IsReallyAlive(unit) &&
            unit->r_ControllableForPlayerId == player &&
            (unit->r_UnitChimp == eChimps.CHIMP_TYPE_CATAPULT || unit->r_UnitChimp == eChimps.CHIMP_TYPE_TREBUCHET);

        /// <summary>Resolve the live owner's package under the simulation lock. Does not spend stone.
        /// Rejects stale, foreign or uninitialized targets. A zero yield must never be charged.</summary>
        public static bool TryQuote(int player, int unitId, int baseStone, int baseShots, out int stone, out int shots)
        {
            stone = baseStone;
            shots = baseShots;
            if (player <= 0 || player > GamePlayerManagerAPI.MAX_PLAYERS || baseStone < 0 || baseShots < 0 ||
                !Engine(player, unitId, out _)) return false;
            if (!Active) return true;
            if (!GameEffects.TryGet(EffectDomain.Unit, unitId, out var subject) || subject.Owner != player) return false;
            var session = GameEffects.Current;
            if (session.Applies(subject, EffectCatalog.SiegeAmmoCost))
                stone = session.Evaluate(subject, EffectCatalog.SiegeAmmoCost, baseStone);
            if (session.Applies(subject, EffectCatalog.SiegeAmmoAmount))
                shots = session.Evaluate(subject, EffectCatalog.SiegeAmmoAmount, baseShots);
            return true;
        }

        private static int Read(GameUnit* unit) => unit->r_StoneAmmoLeft | unit->r_StoneAmmoStacksLeft << 8;
        private static void Write(GameUnit* unit, int value)
        {
            unit->r_StoneAmmoLeft = (byte)value;
            unit->r_StoneAmmoStacksLeft = (byte)(value >> 8);
        }

        internal static int Portion(int cost, int shots, int current, int stock, bool group, out int debit)
        {
            debit = 0;
            if (shots <= 0 || cost < 0 || current < 0 || current >= short.MaxValue || stock < 0) return 0;
            int add = Math.Min(shots, short.MaxValue - current);
            if (group)
            {
                add = Math.Min(add, shots - current);
                if (cost > 0) add = (int)Math.Min(add, (long)stock * shots / cost);
            }
            if (add <= 0) return 0;
            int price = (int)(((long)add * cost + shots - 1) / shots);
            if (price > stock) return 0;
            debit = price;
            return add;
        }

        internal static void RegisterTooltip()
        {
            if (!Presentation.PresentationEvents.TryRegister(Presentation.PresentationOperation.TroopPanelEnter,
                "APIShared_Serp", "SiegeAmmo", null, args =>
                {
                    if (!args.OriginalCompleted || !Equals(args.Parameter, "UnitReload") || args.ViewModel == null) return;
                    var gate = Internal.EngineMonitor.Current;
                    if (gate == null) return;
                    string template = args.ViewModel.TroopsPanelRollover;
                    if (string.IsNullOrEmpty(template)) return;
                    long total = 0, bill = 0;
                    lock (gate)
                    {
                        if (!Active) return;
                        int player = PlayerPerspectiveAPI.GetControlledPlayerId();
                        if (!LocalSelectionAPI.TryCapture(player, out var selection)) return;
                        var ids = new List<int>();
                        for (int i = 0; i < selection.Count; i++)
                            if (Engine(player, selection[i].UnitId, out _)) ids.Add(selection[i].UnitId);
                        if (ids.Count == 0) return;
                        bool group = ids.Count > 1;
                        int price = group ? 10 : GameGlobalsManager.Instance.CatapultRestockStoneCost?.GetValue() ?? 10;
                        int amount = group ? 20 : GameGlobalsManager.Instance.CatapultRestockStoneAmount?.GetValue() ?? 20;
                        foreach (int id in ids)
                        {
                            if (!TryQuote(player, id, price, amount, out int cost, out int shots) ||
                                !Engine(player, id, out var unit)) return;
                            total += Portion(cost, shots, Read(unit), int.MaxValue, group, out int debit);
                            bill += debit;
                        }
                    }
                    // Keep the localized text intact. Fair restocking runs later and supplies
                    // its own shared-pool totals, including the keyboard modifier.
                    int number = 0;
                    string result = System.Text.RegularExpressions.Regex.Replace(template, "[0-9]+",
                        match => ++number == 1 ? total.ToString() : number == 2 ? bill.ToString() : match.Value);
                    if (number >= 2) args.ViewModel.TroopsPanelRollover = result;
                }, out string reason, -100)) throw new InvalidOperationException(reason);
        }

        private const eGoods Stone = eGoods.STORED_STONE_BLOCKS;

        private static bool Charge(int player, int stock, int debit)
        {
            var players = GamePlayerManagerAPI.Instance;
            if (players.GetGoodAmount(player, Stone) != stock || stock < debit) return false;
            if (debit == 0) return true;
            players.RemoveGood(player, Stone, debit);
            if (players.GetGoodAmount(player, Stone) != stock - debit)
                throw new InvalidOperationException("Stone debit did not match the ammunition plan.");
            return true;
        }

        internal static int Single(int player, int id, bool preview, byte* image, ulong caller)
        {
            var globals = GameGlobalsManager.Instance;
            int baseCost = globals.CatapultRestockStoneCost?.GetValue() ?? 10;
            int baseShots = globals.CatapultRestockStoneAmount?.GetValue() ?? 20;
            if (!TryQuote(player, id, baseCost, baseShots, out int cost, out int shots) ||
                !Engine(player, id, out var unit)) return 0;
            int current = Read(unit);
            var players = GamePlayerManagerAPI.Instance;
            int stock = players.GetGoodAmount(player, Stone);
            int add = Portion(cost, shots, current, stock, false, out int debit);
            if (preview) return add > 0 ? 1 : 0;
            if (add > 0)
            {
                if (Charge(player, stock, debit)) Write(unit, current + add);
            }
            else if (Portion(cost, shots, current, int.MaxValue, false, out int demand) > 0 &&
                stock < demand && *(int*)(image + 0x8574B90) != 0 &&
                ((int*)(image + 0x8574BCC))[player] == -1 && ((int*)(image + 0x8574C44))[player] != 0 &&
                players.TryGetPlayerResourcesById(player, out var resources))
            {
                ulong rva = caller - (ulong)image;
                bool automatic = rva == 0x153057 || rva == 0x153156 || rva == 0x1542C6 ||
                    rva == 0x1543C7 || rva == 0x18FD8A;
                var observers = RequestingStone;
                if (observers != null)
                    foreach (Action<int, int, int, bool> observer in observers.GetInvocationList())
                        try { observer(player, id, demand, automatic); }
                        catch (Exception error) { Health.HealthRuntime.Report("ammo request observer", error); }
                resources->r_AIPendingMarketPurchaseAmountStoneBlocks = (uint)demand;
            }
            return 1;
        }

        internal static int Group(int player, int tribe)
        {
            var tribes = GameTribeManagerAPI.Instance;
            if (player <= 0 || player > GamePlayerManagerAPI.MAX_PLAYERS || tribe <= 0 ||
                !tribes.TryGetTribeById(tribe, out var row) || row->r_AliveState != AliveState.IsAlive ||
                row->r_UnitsInGroup == 0) return 0;
            var ids = new List<int>();
            if (!tribes.GetUnits(tribe, ids) || ids.Count != row->r_UnitsInGroup) return 0;
            int stock = GamePlayerManagerAPI.Instance.GetGoodAmount(player, Stone);
            int remaining = stock;
            var changes = new List<(int Id, uint Global, int Before, int After)>();
            foreach (int id in ids)
            {
                if (!Engine(player, id, out var unit)) continue;
                // Vanilla group reload uses a separate fixed 10/20 package.
                if (!TryQuote(player, id, 10, 20, out int cost, out int shots)) return 0;
                int before = Read(unit);
                int add = Portion(cost, shots, before, remaining, true, out int debit);
                if (add == 0) continue;
                changes.Add((id, unit->r_GlobalId, before, before + add));
                remaining -= debit;
            }
            if (changes.Count == 0) return 0;
            var targets = new IntPtr[changes.Count];
            for (int i = 0; i < changes.Count; i++)
            {
                var entry = changes[i];
                if (!Engine(player, entry.Id, out var unit) || unit->r_GlobalId != entry.Global ||
                    Read(unit) != entry.Before) return 0;
                targets[i] = (IntPtr)unit;
            }
            if (!Charge(player, stock, stock - remaining)) return 0;
            for (int i = 0; i < targets.Length; i++) Write((GameUnit*)targets[i], changes[i].After);
            return 1;
        }
    }
}
