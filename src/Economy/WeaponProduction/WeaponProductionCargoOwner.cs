using APIShared.WorldMutations;
using SHCDESE.Interop;

namespace APIShared.Economy
{
    // Owns provenance only. The native carrier cell remains the single quantity,
    // including after partial delivery, save/load, and an authorized retry.
    internal readonly struct WeaponProductionCargoOwner
    {
        private const byte OwnerMask = 15, RemovedFlag = 16, QuarantinedFlag = 32;
        private readonly byte value;

        private WeaponProductionCargoOwner(byte value) { this.value = value; }
        internal int PlayerId => value & OwnerMask;
        internal bool IsKnown => PlayerId != 0;
        internal bool HomeRemoved => (value & RemovedFlag) != 0;
        internal bool IsQuarantined => (value & QuarantinedFlag) != 0;
        internal byte Encoded => value;

        internal static WeaponProductionCargoOwner Issued(int player) =>
            player >= 1 && player <= 8 ? new WeaponProductionCargoOwner((byte)player) : default;

        internal static bool TryDecode(byte flags, out WeaponProductionCargoOwner owner)
        {
            var candidate = new WeaponProductionCargoOwner(flags);
            if ((flags & ~(OwnerMask | RemovedFlag | QuarantinedFlag)) != 0 || candidate.PlayerId < 1 || candidate.PlayerId > 8)
            { owner = default; return false; }
            owner = candidate; return true;
        }

        // A refusal receipt retains custody without authorizing an existing or new home.
        internal WeaponProductionCargoOwner Quarantine() =>
            IsKnown ? new WeaponProductionCargoOwner((byte)(value | QuarantinedFlag)) : this;

        // Called only with a terminal receipt from the world owner and the original
        // immutable batch identity. An invalid/reused lookup never makes this transition.
        internal WeaponProductionCargoOwner ConfirmRemoval(int homeId, uint homeGlobalId, eStructs type,
            WorldMutationRemovedActor removed)
        {
            if (!IsKnown || homeId != removed.ObjectId || homeGlobalId == 0 || homeGlobalId != removed.GlobalId ||
                removed.Owner != PlayerId || removed.NativeType != (int)type) return this;
            return new WeaponProductionCargoOwner((byte)(value | RemovedFlag));
        }

        // The batch's owner is independent of any building now at its old slot.
        // A still-exact original link and a fully cleared link are distinct from
        // assignment to another home. Both shapes still need the world's active lease.
        internal bool MatchesDetachedCarrier(int player, int linkedId, uint linkedGlobalId,
            int issuedHomeId, uint issuedHomeGlobalId) =>
            HomeRemoved && PlayerId == player && issuedHomeId > 0 && issuedHomeGlobalId != 0 &&
            ((linkedId == issuedHomeId && linkedGlobalId == issuedHomeGlobalId) ||
             (linkedId == 0 && linkedGlobalId == 0));
    }
}
