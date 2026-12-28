using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using APIShared.Buildings;
using APIShared.Multiplayer;
using APIShared.Savegames;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Costs
{
    // One receipt per real object generation. The original owner must still own
    // the object. Price changes never revise an existing receipt.
    internal static class PurchaseHistory
    {
        private const string Name = "construction-prices";
        private const int Limit = 7 * 1024 * 1024, Chunk = 1024 * 1024;
        private sealed class Receipt
        {
            internal int Player;
            internal SortedDictionary<string,int> Lines;
        }
        private sealed class Ledger : Dictionary<ConstructionObjectIdentity,Receipt> { internal int Size = 4; }
        private static Ledger ledger = new Ledger();
        private static bool initialized, attempted, loaded, writable = true;
        internal static bool Any => ledger.Count > 0;
        internal static bool Initialize(out string reason)
        {
            reason = null;
            if (initialized) return true;
            if (attempted) { reason = "Price history unavailable."; return false; }
            attempted = true;
            if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out var life, out var diagnostic) ||
                !life.TryRegisterObserver(Name, notification =>
                {
                    if (notification.IsReplay) return;
                    if (!loaded) { ledger = new Ledger(); writable = true; }
                    else Prune();
                    loaded = false;
                }, _ => loaded = false, notification =>
                {
                    if (notification.Phase == MissionInitializationPhase.BeforeLoad) loaded = false;
                }, out diagnostic))
            { reason = diagnostic?.Reason; return false; }
            var save = new VersionedSaveDataRegistration(APISharedPlugin.PluginGuid, Name, 1, 1,
                new[] { "prices/" }, Write, Read)
                { SimulationRelevant = true, RequireMatchingMultiplayerSave = true, RequireAtomicWrite = true };
            if (!VersionedSaveData.TryRegister(save, out _, out reason)) return false;
            if (!MultiplayerResync.TryRegister<Ledger>(APISharedPlugin.PluginGuid, Name, 1, Limit,
                Capture, data => Decode(data.ToArray()), restored => ledger = restored, out reason)) return false;
            initialized = true;
            return true;
        }

        private static int Size(SortedDictionary<string,int> lines)
        {
            int n = 17;
            foreach (var line in lines) n = checked(n + 9 + Encoding.UTF8.GetByteCount(line.Key));
            return n;
        }

        internal static bool CanRecord(PurchasePrice price) =>
            initialized && writable && price.Lines.Count <= 256 && Size(price.Lines) <= Limit - ledger.Size;

        internal static void Record(ConstructionObjectIdentity identity, PurchasePrice price)
        {
            Retire(identity);
            ledger.Add(identity, new Receipt { Player = price.Player, Lines = price.Lines });
            ledger.Size += Size(price.Lines);
        }
        internal static void Retire(ConstructionObjectIdentity identity)
        {
            if (!ledger.TryGetValue(identity, out var receipt)) return;
            ledger.Remove(identity);
            ledger.Size -= Size(receipt.Lines);
        }
        internal static int Paid(ConstructionObjectIdentity identity, int owner, eGoods good, int fallback)
        {
            if (!ledger.TryGetValue(identity, out var receipt) || owner != receipt.Player) return fallback;
            return receipt.Lines.TryGetValue(good.ToString(), out int n) ? n : 0;
        }
        internal static void Refund(ConstructionObjectIdentity identity, int player, int owner, int percentage)
        {
            if (!ledger.TryGetValue(identity, out var receipt)) return;
            Retire(identity);
            if (player != owner || receipt.Player != player) return;
            foreach (var line in receipt.Lines)
            {
                if (PurchaseCosts.Native.TryGetValue(line.Key, out var good))
                {
                    if (identity.Kind != ConstructionObjectKind.Decoration &&
                        new ConstructionCostValues(1,1,1,1,1).GetAmount(good) != 0) continue;
                    int n = HumanConstructionRuntime.QuoteMaterialRefund(good, line.Value, percentage);
                    if (n > 0) GamePlayerManagerAPI.Instance.TryAddGood(player, good, n);
                }
                else
                {
                    int n = (int)Math.Min(int.MaxValue, (long)line.Value * Math.Max(0, percentage) / 100);
                    if (n > 0 && PurchaseCosts.Find(line.Key)?.Return(player, n) != true)
                        Health.HealthRuntime.Report("custom demolition refund", new InvalidOperationException(line.Key));
                }
            }
        }

        private static void Prune()
        {
            foreach (var id in new List<ConstructionObjectIdentity>(ledger.Keys))
                if (HumanConstructionRuntime.CurrentOwner(id) != ledger[id].Player) Retire(id);
        }

        private static byte[] Capture()
        {
            var ids = new List<ConstructionObjectIdentity>(ledger.Keys);
            ids.Sort((a,b) => a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind) :
                a.Slot != b.Slot ? a.Slot.CompareTo(b.Slot) : a.GlobalId.CompareTo(b.GlobalId));
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                writer.Write(ids.Count);
                foreach (var id in ids)
                {
                    var r = ledger[id];
                    writer.Write((byte)id.Kind); writer.Write(id.Slot); writer.Write(id.GlobalId);
                    writer.Write(r.Player); writer.Write(r.Lines.Count);
                    foreach (var line in r.Lines) { writer.Write(line.Key); writer.Write(line.Value); }
                }
                return buffer.ToArray();
            }
        }

        private static Ledger Decode(byte[] data)
        {
            if (data == null || data.Length > Limit) throw new InvalidDataException();
            var restored = new Ledger();
            using (var reader = new BinaryReader(new MemoryStream(data), new UTF8Encoding(false, true)))
            {
                int count = reader.ReadInt32();
                if (count < 0 || count > data.Length / 17) throw new InvalidDataException();
                for (int i = 0; i < count; i++)
                {
                    var id = new ConstructionObjectIdentity((ConstructionObjectKind)reader.ReadByte(), reader.ReadInt32(), reader.ReadUInt32());
                    int player = reader.ReadInt32(), n = reader.ReadInt32();
                    if (!id.IsValid || player <= 0 || player > GamePlayerManagerAPI.MAX_PLAYERS || n < 0 || n > 256)
                        throw new InvalidDataException();
                    var lines = new SortedDictionary<string,int>(StringComparer.Ordinal);
                    for (int k = 0; k < n; k++)
                    {
                        string key = reader.ReadString();
                        int amount = reader.ReadInt32();
                        if (amount <= 0 || key.Length > 600 || (!key.StartsWith("mod/", StringComparison.Ordinal) &&
                            !PurchaseCosts.Native.ContainsKey(key))) throw new InvalidDataException();
                        lines.Add(key, amount);
                    }
                    restored.Add(id, new Receipt { Player = player, Lines = lines });
                    restored.Size += Size(lines);
                }
                if (reader.BaseStream.Position != data.Length || restored.Size > Limit) throw new InvalidDataException();
            }
            return restored;
        }

        private static bool Write(VersionedSaveWriter writer)
        {
            if (!writable) return false;
            var bytes = Capture();
            for (int i = 0; i < bytes.Length; i += Chunk)
            {
                byte[] part = new byte[Math.Min(Chunk, bytes.Length - i)];
                Array.Copy(bytes, i, part, 0, part.Length);
                writer.Write("prices/" + (i / Chunk).ToString(System.Globalization.CultureInfo.InvariantCulture), part);
            }
            return true;
        }
        private static void Read(VersionedSaveLoad load)
        {
            loaded = true;
            ledger = new Ledger();
            writable = load.Status == VersionedSaveLoadStatus.NoRecord || load.Status == VersionedSaveLoadStatus.OutOfScope;
            if (load.Status != VersionedSaveLoadStatus.Restored) return;
            using (var data = new MemoryStream())
            {
                for (int i = 0; i < load.Entries.Count; i++)
                {
                    byte[] part = load.Entries["prices/" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)];
                    if (part.Length > Limit - data.Length) throw new InvalidDataException();
                    data.Write(part, 0, part.Length);
                }
                ledger = Decode(data.ToArray());
                writable = true;
            }
        }
    }
}
