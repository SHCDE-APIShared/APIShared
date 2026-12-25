using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using APIShared.Modifiers;
using APIShared.NativeSites;
using RedBird.Abstractions.Hooks;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Hooks.Transaction;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Economy
{
    internal static partial class MarketPriceNativeRuntime
    {
        internal const string EffectSites = "Economy.MarketEffects";
        private static readonly NativeHookPublicationState Trades = new NativeHookPublicationState();
        internal static bool MarketReady => Trades.IsReady;

        // Exact complete functions in the audited image. Only the first four entries
        // are detoured. Sales reuse the very same quantity helpers as the HUD.
        private static readonly (int rva, int size, int displaced, string digest)[] Contracts =
        {
            (0xCEB00, 11, 10, "60CC519B30B3F7C320E6A293BC13F511739CF5EC2F081E9F0A15BA831CCFAA19"),
            (0xCEB50, 63, 6, "E45E8CDCD6195E0894B17F40A031DFFC517B0EE546C11A08043B92AC507E13C7"),
            (0xCEBB0, 63, 6, "561D3FAB9FC03CBA3B2FC3B0D95066ABAF045E0B15C032477D706853A54A46FD"),
            (0xD0380, 555, 6, "F61D65B94E3089FA60BE490EF828FA48375B2A226C9FFEB4CA54B01864BC7CC0"),
            (0xCE5E0, 79, 0, "B05852B51E1AD6D8556F0731BAC2C8B36C5DF8BECF874250631BC597B5946705"),
            (0xCE630, 75, 0, "BC5CE05D11D6DFDE58D4FDC3580A83C82C8B63EF068B170CCDAB7A7F47F55A49")
        };

        internal static NativeSiteSpan[] EffectSpans()
        {
            var result = new System.Collections.Generic.List<NativeSiteSpan>();
            foreach (var c in Contracts)
            {
                if (c.displaced != 0) result.Add(new NativeSiteSpan(c.rva, c.displaced, NativeSiteMode.Exclusive));
                result.Add(new NativeSiteSpan(c.rva + c.displaced, c.size - c.displaced, NativeSiteMode.Observe));
            }
            return result.ToArray();
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Lot(IntPtr manager, int player, int good);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Automatic(IntPtr manager, int player);
        private static readonly DetourHandle<Lot> Purchase = new DetourHandle<Lot>();
        private static readonly DetourHandle<Lot> Sale = new DetourHandle<Lot>();
        private static readonly DetourHandle<Lot> LargeSale = new DetourHandle<Lot>();
        private static readonly DetourHandle<Automatic> Auto = new DetourHandle<Automatic>();
        private static Lot normalAmount, largeAmount;

        internal static bool EnableMarketEffects(out string reason)
        {
            reason = string.Empty;
            HookTransaction pending = null;
            bool claimed = false;
            var sites = ApiSharedRuntime.ProcessInstance.NativeOwnership;
            try
            {
                Trades.ThrowIfUnavailable();
                if (Trades.IsReady) return true;
                if (!AiMarketNativeRuntime.IsAvailable) throw new InvalidOperationException(AiMarketNativeRuntime.Diagnostic);
                MarketPriceModifiers.EnableEffects();
                if (!MarketGoodsReport.Install(out string diagnostic)) throw new InvalidOperationException(diagnostic);
                var bytes = new byte[Contracts.Length][];
                using (var sha = SHA256.Create())
                for (int i = 0; i < Contracts.Length; i++)
                {
                    var c = Contracts[i];
                    IntPtr address = module + c.rva;
                    NativeForeignPatchGuard.RequireUnpatched((ulong)address.ToInt64(), c.size, "market effects", EffectSites);
                    bytes[i] = new byte[c.size];
                    Marshal.Copy(address, bytes[i], 0, c.size);
                    if (BitConverter.ToString(sha.ComputeHash(bytes[i])).Replace("-", "") != c.digest)
                        throw new InvalidOperationException($"Unexpected market function at {c.rva:X}.");
                }
                normalAmount = Marshal.GetDelegateForFunctionPointer<Lot>(module + Contracts[4].rva);
                largeAmount = Marshal.GetDelegateForFunctionPointer<Lot>(module + Contracts[5].rva);
                ApiSharedNativeSites.Claim(sites, EffectSites, EffectSpans(), message => new InvalidOperationException(message));
                claimed = true;
                pending = new HookTransaction(region, SHCDESE.BepInEx.Bootstrap.Plugin.Instance.LoggerFactory,
                    new HookTransactionOptions { FailureMode = TransactionFailureMode.RollbackAndThrow, OwnsHooks = true,
                        InstallOnCommit = false, Backend = NativeStartupPatchWindow.Backend(Backend) });
                pending.AddDetour(Purchase, HookTarget.FromAddress((ulong)(module + Contracts[0].rva).ToInt64()), (Lot)BuyLot);
                pending.AddDetour(Sale, HookTarget.FromAddress((ulong)(module + Contracts[1].rva).ToInt64()), (Lot)SellLot);
                pending.AddDetour(LargeSale, HookTarget.FromAddress((ulong)(module + Contracts[2].rva).ToInt64()), (Lot)SellLarge);
                pending.AddDetour(Auto, HookTarget.FromAddress((ulong)(module + Contracts[3].rva).ToInt64()), (Automatic)AutoTrade);
                var result = pending.Commit();
                if (!result.IsCompleteSuccess || !Purchase.Success || !Sale.Success || !LargeSale.Success || !Auto.Success)
                    throw new InvalidOperationException("Incomplete market effect hooks.");
                void Verify(bool installed)
                {
                    NativeIndirectEntry.Validate(Purchase.Hook, module + Contracts[0].rva, bytes[0], Contracts[0].displaced, installed);
                    NativeIndirectEntry.Validate(Sale.Hook, module + Contracts[1].rva, bytes[1], Contracts[1].displaced, installed);
                    NativeIndirectEntry.Validate(LargeSale.Hook, module + Contracts[2].rva, bytes[2], Contracts[2].displaced, installed);
                    NativeIndirectEntry.Validate(Auto.Hook, module + Contracts[3].rva, bytes[3], Contracts[3].displaced, installed);
                }
                Verify(false);
                NativeHookPublication.Enable(pending, result, Trades, typeof(MarketPriceNativeRuntime), () => Verify(true));
                NativeApiLog.Info(log, "Market effects reference-rva CEB00, CEB50, CEBB0, D0380, CE5E0, CE630.");
                return true;
            }
            catch (Exception error)
            {
                Trades.RollbackUnpublished(pending, () => { if (claimed) ApiSharedNativeSites.Release(sites, EffectSites); });
                reason = "Market effects unavailable: " + error.Message;
                NativeApiLog.Error(log, reason);
                return false;
            }
        }

        private static int BuyLot(IntPtr manager, int player, int good)
        {
            int value = Purchase.Original(manager, player, good);
            try { return MarketEffects.Resolve(GameEffects.Current, player, good, true, value); }
            catch (Exception error) { Health.HealthRuntime.Report("market purchase", error); return value; }
        }

        private static int SellLot(IntPtr manager, int player, int good)
            => SaleTotal(manager, player, good, normalAmount, Sale.Original);
        private static int SellLarge(IntPtr manager, int player, int good)
            => SaleTotal(manager, player, good, largeAmount, LargeSale.Original);

        private static int SaleTotal(IntPtr manager, int player, int good, Lot quantity, Lot original)
        {
            try
            {
                var session = GameEffects.Current;
                if (MarketEffects.Active(session) && good > 0 && good < (int)eGoods.Count)
                {
                    int price = MarketEffects.Read(manager, good, false);
                    int resolved = MarketEffects.Resolve(session, player, good, false, price);
                    if (price != resolved) return resolved / 5 * quantity(manager, player, good);
                }
            }
            catch (Exception error) { Health.HealthRuntime.Report("market sale", error); }
            return original(manager, player, good);
        }

        // D0380 uses its manager argument only to form the first pair address
        // (D040A). The rest of the function uses real module globals. Pass a
        // private table for this synchronous invocation, never a global override.
        private static unsafe void AutoTrade(IntPtr manager, int player)
        {
            IntPtr input = manager;
            try
            {
                var session = GameEffects.Current;
                if (MarketEffects.Active(session) && player > 0 && player <= GamePlayerManagerAPI.MAX_PLAYERS)
                {
                    int* prices = stackalloc int[(int)eGoods.Count * 2];
                    for (int i = 1; i < (int)eGoods.Count; i++)
                    {
                        prices[i * 2] = MarketEffects.Resolve(session, player, i, true, MarketEffects.Read(manager, i, true));
                        prices[i * 2 + 1] = MarketEffects.Resolve(session, player, i, false, MarketEffects.Read(manager, i, false));
                    }
                    input = (IntPtr)prices - BuyPriceTableOffset;
                }
            }
            catch (Exception error) { Health.HealthRuntime.Report("automatic trade", error); }
            Auto.Original(input, player);
        }
    }
}
