using System;
using System.Collections.Generic;
using APIShared.Multiplayer;
using APIShared.Units.AiMilitary.Native;
using APIShared.Units.AiMilitary.Orders;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Units.AiMilitary
{
    internal sealed unsafe partial class AiMilitaryService
    {
        private const string TrainingFeature = "ai-recruit-completion-v2";
        private volatile bool trainingReady, trainingAgreed;
        private bool trainingActive;
        private readonly List<Trainee> training = new List<Trainee>();

        // Non-owning index of native state. No retained pointers, deadlines or
        // private order copies. Rebuild in unit ID order on load and after repair.
        // The native membership may be missing or ambiguous on import.
        // Such an identity may be protected, never granted a group or order.
        private const int ProtectionOnly = -2;
        private readonly struct Trainee
        {
            internal readonly AiUnitRef Unit;
            internal readonly int Owner;
            internal readonly eChimps Type;
            internal readonly AiNativeGroup Group;
            internal readonly ushort Role;
            internal readonly int Reservation;
            internal Trainee(int id, GameUnit* unit, AiNativeGroup group, int reservation = -1)
            {
                Unit = new AiUnitRef(id, unit->r_GlobalId);
                Owner = unit->r_ControllableForPlayerId;
                Group = group;
                Reservation = reservation;
                Role = unit->r_AITribeRole;
                Type = unit->r_TransformIntoUnitOfType;
            }
        }

        internal void RegisterTrainingAgreement() =>
            SimulationAgreement.Register(APISharedPlugin.PluginGuid, TrainingFeature, false,
                () => trainingReady && ready && AiMilitaryNativeObservers.IsReady,
                enabled => trainingAgreed = enabled);

        internal void RegisterTraining()
        {
            if (!ready) throw new InvalidOperationException(failure);
            if (!UnitVariantValuesRuntime.EnsureInstalled(UnitVariantRecruitNative.Install, out string unavailable))
                throw new InvalidOperationException("Recruitment selection guards unavailable. " + unavailable);
            if (!Simulation.SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid,
                "ai-military/training", AdvanceTraining, out string reason, 150))
                throw new InvalidOperationException("AI recruitment completion requires simulation ticks. " + reason);
            trainingReady = true;
        }

        private bool Managed(int id, uint global) =>
            tracked.TryGetValue(id, out var entry) && entry.Unit.GlobalId == global;

        // 117000 uses four ordinary preliminary slots and a separate slot for
        // type 37. Both halves of the identity must belong to this player.
        private static bool Preliminary(GamePlayerResources* resources, AiNativeGroup group)
        {
            byte* player = (byte*)resources;
            for (int i = 0; i < 4; i++)
                if (((ushort*)(player + 0x225C))[i] == group.Id &&
                    ((uint*)(player + 0x2264))[i] == group.GlobalId) return true;
            return *(int*)(player + 0x38F8) == group.Id && *(uint*)(player + 0x38FC) == group.GlobalId;
        }

        private static int RaidSlot(GamePlayerResources* resources, AiNativeGroup group)
        {
            for (int slot = RecruitmentPolicy.FirstRaidSlot; slot <= RecruitmentPolicy.LastRaidSlot; slot++)
                if (resources->r_AITribeIdsByStorageRole[slot] == group.Id &&
                    resources->r_AITribeGlobalIdsByStorageRole[slot] == group.GlobalId) return slot;
            return -1;
        }

        private void RememberTrainee(int id, GameUnit* unit, AiNativeGroup group, int reservation = -1)
        {
            int index = training.Count;
            while (index > 0 && training[index - 1].Unit.UnitId > id) index--;
            var item = new Trainee(id, unit, group, reservation);
            if (index > 0 && training[index - 1].Unit.UnitId == id) training[index - 1] = item;
            else training.Insert(index, item);
        }

        // Effective Original boundary of SE's 11D370 wrapper. The first call
        // from 117000 must run. A later AI classifier has already set the role.
        private bool DeferAssignment(int id, int target)
        {
            if (!trainingActive || repairing || worldChanging || !UnitAccess.TryGetById(id, out GameUnit* u, out _) ||
                u == null || u->r_GlobalId == 0 || Managed(id, u->r_GlobalId)) return false;
            if (BlockCivilian(id, u, target)) return true;
            if (!IsTraining(u)) return false;
            int owner = u->r_ControllableForPlayerId;
            var players = GamePlayerManagerAPI.Instance;
            if (owner < 1 || owner > 8 || !players.IsAIPlayer(owner) ||
                !players.TryGetPlayerResourcesById(owner, out var resources) || resources == null ||
                !backend.TryGetGroup(target, owner, out var next)) return false;
            if (Preliminary(resources, next))
            {
                RememberTrainee(id, u, next);
                return false;
            }
            AiNativeGroup prior = default;
            bool defer = u->r_AITribeRole == RecruitmentPolicy.Raid && u->r_TribeId != target &&
                backend.TryGetGroup(u->r_TribeId, owner, out prior) && prior.GlobalId == u->N000000AF &&
                backend.HasMember(prior, id) && !backend.HasMember(next, id) &&
                RecruitmentPolicy.DelayMembership(u->r_AITribeRole, Preliminary(resources, prior), RaidSlot(resources, next));
            // Engineers can receive role 22 immediately after the native assignment.
            RememberTrainee(id, u, defer ? prior : next);
            return defer;
        }

        // A save can contain the single transitional life-state 4. Index it
        // before the next simulation update, which may already convert the unit.
        // On load vanilla can clear the preliminary tribe ID and leader, leaving
        // the old global ID in the unit. It is an identity check, never a pointer.
        private void RebuildTraining()
        {
            training.Clear();
            cleanup.Clear();
            if (!trainingActive) return;
            for (int id = 1; id < UnitIdLimit; id++)
            {
                if (!UnitAccess.TryGetById(id, out GameUnit* unit, out _) || unit == null ||
                    unit->r_GlobalId == 0 ||
                    Managed(id, unit->r_GlobalId)) continue;
                int owner = unit->r_ControllableForPlayerId;
                if (owner < 1 || owner > 8 || !GamePlayerManagerAPI.Instance.IsAIPlayer(owner)) continue;
                if (RecruitmentPolicy.IsArmyRole(unit->r_AITribeRole) &&
                    (Phase(unit) == RecruitmentPhase.Civilian ||
                    (unit->r_AliveState == AliveState.Unknown && Worker(unit->r_TransformIntoUnitOfType))))
                {
                    cleanup.Add(new AiUnitRef(id, unit->r_GlobalId));
                    continue;
                }
                if (!IsTraining(unit)) continue;
                // Even when a reservation cannot be proven, a paid native
                // transformation still needs protection against a second hire.
                RememberTrainee(id, unit, default, ProtectionOnly);
                if (!RecruitmentPolicy.IsArmyRole(unit->r_AITribeRole)) continue;
                if (unit->r_TribeId == 0)
                {
                    int slot = -1;
                    if (unit->r_AITribeRole != RecruitmentPolicy.Raid && unit->N000000AF != 0 &&
                        GamePlayerManagerAPI.Instance.TryGetPlayerResourcesById(owner, out var resources) && resources != null)
                    {
                        for (int k = 0; k < 300; k++)
                        {
                            if (resources->r_AITribeGlobalIdsByStorageRole[k] != unit->N000000AF ||
                                !RecruitmentPolicy.IsReservationSlot(unit->r_AITribeRole, k)) continue;
                            if (slot >= 0) { slot = -1; break; }
                            slot = k;
                        }
                    }
                    if (RecruitmentPolicy.CanResumeDetached(unit->r_AITribeRole, unit->r_TribeLeaderUnitId,
                        unit->N000000AF, unit->r_SelectionAllowed != 0, slot))
                        RememberTrainee(id, unit, new AiNativeGroup(0, unit->N000000AF, owner), slot);
                }
                else if (backend.TryGetGroup(unit->r_TribeId, owner, out var group) &&
                    group.GlobalId == unit->N000000AF && backend.HasMember(group, id))
                    RememberTrainee(id, unit, group);
            }
        }

        private void AdvanceTraining(int tick)
        {
            if (!trainingActive || repairing || worldChanging || (training.Count == 0 && cleanup.Count == 0)) return;
            long world = generation;
            try
            {
                CleanLegacyWorkers(world);
                for (int i = 0; i < training.Count && world == generation;)
                {
                    var item = training[i];
                    if (!TryUnit(item.Unit, out var u) || u->r_ControllableForPlayerId != item.Owner ||
                        !Eligible(item.Unit.UnitId, u))
                    { training.RemoveAt(i); continue; }
                    var phase = Phase(u);
                    if (u->r_TransformIntoUnitOfType != item.Type || phase == RecruitmentPhase.Civilian)
                    {
                        training.RemoveAt(i);
                        if (phase == RecruitmentPhase.Civilian) CleanWorker(item.Unit, u);
                        continue;
                    }
                    if (phase == RecruitmentPhase.Interrupted) phase = ResumeTraining(u);
                    if (item.Reservation == ProtectionOnly || u->r_TribeId != item.Group.Id ||
                        u->N000000AF != item.Group.GlobalId)
                    {
                        // A disbanded reservation never authorizes a transfer.
                        if (phase == RecruitmentPhase.Training) { i++; continue; }
                        training.RemoveAt(i); continue;
                    }
                    if (item.Reservation >= 0 && (phase == RecruitmentPhase.Training || phase == RecruitmentPhase.Ready))
                    {
                        if (!RestoreReservation(item, u, world, out var replacement))
                        {
                            if (generation != world) return;
                            if (phase == RecruitmentPhase.Training)
                            {
                                training[i] = new Trainee(item.Unit.UnitId, u, default, ProtectionOnly);
                                i++;
                                continue;
                            }
                            training.RemoveAt(i); continue;
                        }
                        item = training[i] = replacement;
                    }
                    if (phase == RecruitmentPhase.Training || phase == RecruitmentPhase.Converting)
                    {
                        if (RecruitmentPolicy.MarkedDuringTraining(u->r_AITribeRole, item.Role, phase) &&
                            u->r_SelectionAllowed == 0 && (item.Group.Id == 0 || backend.HasMember(item.Group, item.Unit.UnitId)) &&
                            GamePlayerManagerAPI.Instance.IsAIPlayer(item.Owner))
                            u->r_AITribeRole = item.Role;
                        i++;
                        continue;
                    }
                    training.RemoveAt(i);
                    if (phase == RecruitmentPhase.Ready && UnitAccess.IsReallyAlive(u) &&
                        RecruitmentPolicy.IsArmyRole(u->r_AITribeRole)) CompleteTraining(item, u, world);
                }
            }
            catch (Exception error)
            {
                Report("recruit-completion", error);
                SimulationAgreement.ReportFault(APISharedPlugin.PluginGuid, TrainingFeature, "completion", error.Message);
            }
        }

        // Recreate a lost reservation only during simulation. Rebuilding the
        // index itself must never allocate groups inside a resync boundary.
        private bool RestoreReservation(Trainee item, GameUnit* u, long world, out Trainee replacement)
        {
            replacement = default;
            int id = item.Unit.UnitId;
            var players = GamePlayerManagerAPI.Instance;
            if (u->r_AITribeRole != item.Role || u->r_TribeLeaderUnitId != 0 || !UnitAccess.IsReallyAlive(u) ||
                !players.IsAIPlayer(item.Owner) || !players.TryGetPlayerResourcesById(item.Owner, out var resources) ||
                !backend.TryRestoreReservation(resources, item.Owner, item.Reservation, item.Role, item.Group.GlobalId,
                    out var group) || world != generation) return false;
            int previous = permittedUnit;
            permittedUnit = id;
            try
            {
                if (!backend.TryAdmit(id, item.Unit.GlobalId, group, item.Role,
                    new AiCurrentOrder(AiOrderKind.Idle), out string failure))
                {
                    if (generation == world) Report("restore-reservation", new InvalidOperationException(failure));
                    return false;
                }
                if (world != generation) return false;
                replacement = new Trainee(id, u, group);
                return true;
            }
            finally { permittedUnit = previous; }
        }

        private void CompleteTraining(Trainee item, GameUnit* u, long world)
        {
            var players = GamePlayerManagerAPI.Instance;
            int owner = item.Owner, id = item.Unit.UnitId;
            if (owner < 1 || owner > 8 || !players.IsAIPlayer(owner) ||
                !players.TryGetPlayerResourcesById(owner, out var resources) || resources == null) return;
            var group = item.Group;
            if (group.Id != 0 && !backend.HasMember(group, id)) return;
            if (group.Id == 0 && u->r_TribeLeaderUnitId != 0) return;

            if (group.Id == 0 || Preliminary(resources, group))
            {
                if (item.Role != RecruitmentPolicy.Raid || u->r_AITribeRole != item.Role ||
                    !backend.TryResolveGroup(owner, id, RecruitmentPolicy.Raid, -1, out var raid, out _) ||
                    generation != world || RaidSlot(resources, raid) < 0 || raid.Equals(group)) return;
                // Admission and order initialization are independent. Failure to
                // route a member must not undo the vanilla recruitment.
                if (!backend.TryAdmit(id, item.Unit.GlobalId, raid, RecruitmentPolicy.Raid,
                    new AiCurrentOrder(AiOrderKind.Idle), out string failure, group))
                {
                    Report("raid-join", new InvalidOperationException(failure));
                    return;
                }
                group = raid;
            }
            if (generation != world || !TryUnit(item.Unit, out u) || u->r_TribeId != group.Id ||
                !RecruitmentPolicy.CanInherit(u->r_AITribeRole, u->r_AIState, u->r_SelectionAllowed != 0) ||
                !orders.TryGetCurrent(world, group, out var order, out _) ||
                order.Kind == AiOrderKind.Idle || order.Kind == AiOrderKind.Stop) return;
            backend.InitializeConvertedMember(id, item.Unit.GlobalId, group, order);
        }
    }
}
