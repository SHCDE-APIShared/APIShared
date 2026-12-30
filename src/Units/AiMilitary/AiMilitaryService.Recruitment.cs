using System;
using System.Collections.Generic;
using APIShared.Multiplayer;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Units.AiMilitary
{
    internal sealed unsafe partial class AiMilitaryService
    {
        private readonly List<AiUnitRef> cleanup = new List<AiUnitRef>();

        // Native 194AA0 worker table. Never infer civilian status from
        // selectability alone (towers, machines, engineers and dying units).
        private static bool Worker(eChimps type) =>
            type == eChimps.CHIMP_TYPE_WOODCUTTER || type == eChimps.CHIMP_TYPE_FLETCHER ||
            (type >= eChimps.CHIMP_TYPE_HUNTER && type <= eChimps.CHIMP_TYPE_QUARRY_GRUNT) ||
            (type >= eChimps.CHIMP_TYPE_PITCHMAN && type <= eChimps.CHIMP_TYPE_TANNER) ||
            (type >= eChimps.CHIMP_TYPE_MINER1 && type <= eChimps.CHIMP_TYPE_HEALER) ||
            type == eChimps.CHIMP_TYPE_INNKEEPER || type == eChimps.CHIMP_TYPE_FIREMAN;

        private static RecruitmentPhase Phase(GameUnit* u)
        {
            bool peasant = u->r_UnitChimp == eChimps.CHIMP_TYPE_PEASANT;
            var target = u->r_TransformIntoUnitOfType;
            bool civilian = peasant ? Worker(target) ||
                ((target == eChimps.CHIMP_TYPE_PEASANT || target == eChimps.CHIMP_TYPE_NULL) &&
                u->r_AIState == 7) : Worker(u->r_UnitChimp);
            return RecruitmentPolicy.Classify(peasant, u->r_AliveState == AliveState.IsAlive,
                u->r_AliveState == AliveState.Unknown, u->r_AIState, AiMilitaryCatalog.IsMilitary(target),
                u->N0000026E == 1 && u->UnknownRelevant2_2 == 1 && u->r_IsKilledByProjectile == 0, u->r_SelectionAllowed != 0,
                civilian, u->r_UnitChimp == target);
        }

        private static bool IsTraining(GameUnit* u)
        {
            var phase = Phase(u);
            return phase == RecruitmentPhase.Training || phase == RecruitmentPhase.Converting ||
                phase == RecruitmentPhase.Interrupted;
        }

        // 1819D0 / 190CA0 write state and resume as one dword. Re-establish
        // that pair only. Preserve progress, employer, payment and quota data.
        private static RecruitmentPhase ResumeTraining(GameUnit* u)
        {
            var phase = Phase(u);
            if (phase != RecruitmentPhase.Interrupted) return phase;
            u->r_AIState = RecruitmentPolicy.TrainingState;
            u->r_ResumeAIState = 0;
            return RecruitmentPhase.Training;
        }

        private bool RecruitmentLive => trainingActive && !repairing && !worldChanging;
        private bool Eligible(int id, GameUnit* u) => u->r_GlobalId != 0 &&
            u->r_ControllableForPlayerId >= 1 && u->r_ControllableForPlayerId <= 8 &&
            !Managed(id, u->r_GlobalId) && GamePlayerManagerAPI.Instance.IsAIPlayer(u->r_ControllableForPlayerId);

        // 11B520 writes 101 before it asks 196280 for the actual route.
        // Refuse only the recruit's route. Ready siblings still get theirs.
        internal bool RejectRecruitMove(int id)
        {
            if (!RecruitmentLive || training.Count == 0) return false;
            try
            {
                if (!UnitAccess.TryGetById(id, out var u, out _) || u == null ||
                    u->r_UnitChimp != eChimps.CHIMP_TYPE_PEASANT || !Eligible(id, u)) return false;
                var phase = ResumeTraining(u);
                return phase == RecruitmentPhase.Training || phase == RecruitmentPhase.Converting;
            }
            catch (Exception e) { RecruitmentFault(e); return false; }
        }

        // Catch route-free dispatch branches and native writers between
        // folds. Only visit pending identities, never the full unit pool.
        internal void ProtectRecruits(int owner, int group = 0)
        {
            if (!RecruitmentLive || training.Count == 0) return;
            try
            {
                foreach (var item in training)
                {
                    if ((owner != 0 && item.Owner != owner) || !TryUnit(item.Unit, out var u) ||
                        u->r_ControllableForPlayerId != item.Owner || !RecruitmentPolicy.IsInterruptedOrder(u->r_AIState) ||
                        u->r_TransformIntoUnitOfType != item.Type || (group != 0 && u->r_TribeId != group) ||
                        !Eligible(item.Unit.UnitId, u)) continue;
                    ResumeTraining(u);
                }
            }
            catch (Exception e) { RecruitmentFault(e); }
        }

        private void RecruitmentFault(Exception error)
        {
            Report("recruit-guard", error);
            SimulationAgreement.ReportFault(APISharedPlugin.PluginGuid, TrainingFeature, "guard", error.Message);
        }

        // 30310 and 303E0 can run after removal, before assignment.
        // Do not call another native removal from inside the assignment hook.
        private bool BlockCivilian(int id, GameUnit* u, int target)
        {
            if (!RecruitmentPolicy.IsArmyRole(u->r_AITribeRole) || Phase(u) != RecruitmentPhase.Civilian ||
                !Eligible(id, u)) return false;
            int owner = u->r_ControllableForPlayerId;
            // Keep unrelated assignments (for example map scripts) intact.
            if (!backend.TryGetGroup(target, owner, out var group) ||
                !IsReservedGroup(owner, group, u->r_AITribeRole)) return false;
            if (u->r_TribeId == 0) u->r_AITribeRole = 0;
            else cleanup.Add(new AiUnitRef(id, u->r_GlobalId));
            return true;
        }

        private static bool IsReservedGroup(int owner, Native.AiNativeGroup group, int role)
        {
            if (!GamePlayerManagerAPI.Instance.TryGetPlayerResourcesById(owner, out var resources) ||
                resources == null || group.Id == 0 || group.GlobalId == 0) return false;
            if (role == RecruitmentPolicy.Raid) return RaidSlot(resources, group) >= 0;
            for (int slot = 0; slot < 300; slot++)
                if (resources->r_AITribeIdsByStorageRole[slot] == group.Id &&
                    resources->r_AITribeGlobalIdsByStorageRole[slot] == group.GlobalId &&
                    RecruitmentPolicy.IsReservationSlot(role, slot)) return true;
            return false;
        }

        private void CleanLegacyWorkers(long world)
        {
            // Callbacks can append work or replace the world.
            int count = cleanup.Count;
            for (int i = 0; i < count && generation == world; i++)
            {
                var item = cleanup[i];
                if (TryUnit(item, out var u)) CleanWorker(item, u);
            }
            if (count != 0 && generation == world) cleanup.RemoveRange(0, count);
        }

        private void CleanWorker(AiUnitRef item, GameUnit* u)
        {
            if (!Eligible(item.UnitId, u) || Phase(u) != RecruitmentPhase.Civilian ||
                !RecruitmentPolicy.IsArmyRole(u->r_AITribeRole)) return;
            int owner = u->r_ControllableForPlayerId;
            ushort role = u->r_AITribeRole;
            if (u->r_TribeId != 0)
            {
                if (!backend.TryGetGroup(u->r_TribeId, owner, out var group) ||
                    group.GlobalId != u->N000000AF || !backend.HasMember(group, item.UnitId) ||
                    !IsReservedGroup(owner, group, role)) return;
                if (!backend.TryDetach(item.UnitId, item.GlobalId, out _) ||
                    !TryUnit(item, out u) || u->r_ControllableForPlayerId != owner ||
                    !Eligible(item.UnitId, u) || Phase(u) != RecruitmentPhase.Civilian) return;
            }
            if (u->r_TribeId == 0 && u->r_AITribeRole == role) u->r_AITribeRole = 0;
        }
    }
}
