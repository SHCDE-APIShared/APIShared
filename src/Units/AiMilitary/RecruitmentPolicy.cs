namespace APIShared.Units.AiMilitary
{
    internal enum RecruitmentPhase { None, Training, Interrupted, Converting, Ready, Civilian }

    // Values here are the native unit roles at +0xA82, not public assignment
    // options or player storage slots. The two domains are deliberately separate.
    internal static class RecruitmentPolicy
    {
        internal const int Raid = 2;
        internal const int TrainingState = 109;
        internal const int FirstRaidSlot = 180, LastRaidSlot = 185;

        // State writes audited in 11B520 (including its 122 fallback),
        // 11E960 / 122B40, 11D6A0 and idle restart in 12A8F0. Reject
        // death, cancellation and unrelated special states by default.
        internal static bool IsInterruptedOrder(int state) =>
            state == 0 || state == 101 || state == 103 || state == 120 || state == 122;

        // State 101 alone is ordinary movement. Both civilian and military
        // hires write the marker. Only a positive forward transformation
        // with a military target can own a protected recruitment slot.
        internal static RecruitmentPhase Classify(bool peasant, bool alive, bool converting,
            int state, bool militaryTarget, bool forward, bool selectable, bool worker, bool matched)
        {
            if (peasant && militaryTarget)
            {
                if (converting) return RecruitmentPhase.Converting;
                if (!alive || selectable || !forward) return RecruitmentPhase.None;
                if (state == TrainingState) return RecruitmentPhase.Training;
                return IsInterruptedOrder(state) ? RecruitmentPhase.Interrupted : RecruitmentPhase.None;
            }
            if (!alive) return RecruitmentPhase.None;
            if (!selectable && worker) return RecruitmentPhase.Civilian;
            return !peasant && militaryTarget && matched ? RecruitmentPhase.Ready : RecruitmentPhase.None;
        }

        // ABA20 marks even non-selectable peasants on covered tiles at ABDA8.
        // Never reinterpret a spawned troop, an actual new order or a different group.
        internal static bool MarkedDuringTraining(int current, int intended, RecruitmentPhase phase) =>
            current == 50 && IsArmyRole(intended) && phase == RecruitmentPhase.Training;

        internal static bool CanResumeDetached(int role, int leader, uint previousGroup, bool selectable, int slot = -1) =>
            leader == 0 && previousGroup != 0 && !selectable && (role == Raid || IsReservationSlot(role, slot));

        // Native AITribeStorageRole16 ranges. A matching global alone is not
        // enough. Never use a military role number as an array subscript.
        internal static bool IsReservationSlot(int role, int slot)
        {
            switch (role)
            {
                case 1: return slot == 0 || slot == 1 || (slot >= 20 && slot <= 163) ||
                    (slot >= 200 && slot <= 279);
                case 4: return slot >= 170 && slot <= 179;
                case 16: return slot == 15 || slot == 16;
                case 17: return slot >= 186 && slot <= 188;
                case 19: return slot == 190 || slot == 191;
                case 20: return slot >= 192 && slot <= 199;
                default: return slot >= 0 && slot == FixedSlot(role);
            }
        }

        internal static int FixedSlot(int role)
        {
            switch (role)
            {
                case 5: return 10;
                case 6: return 166;
                case 7: return 167;
                case 10: return 18;
                case 11: return 17;
                case 12: return 11;
                case 13: return 12;
                case 14: return 13;
                case 15: return 14;
                case 18: return 189;
                case 22: return 165;
                default: return -1;
            }
        }

        internal static bool IsArmyRole(int role) =>
            role == 1 || role == Raid || (role >= 4 && role <= 7) ||
            (role >= 10 && role <= 20) || role == 22;

        // Only the raid selector is independent of member counts and position choices.
        // 4096A counts physical diggers; 2EDC7 counts engineers. Defense and siege
        // windows can choose a different position if an existing reservation disappears.
        internal static bool DelayMembership(int role, bool trainingGroup, int targetSlot) =>
            role == Raid && trainingGroup && targetSlot >= FirstRaidSlot && targetSlot <= LastRaidSlot;

        internal static bool CanInherit(int role, int state, bool selectable) =>
            IsArmyRole(role) && selectable && state == 0;
    }
}
