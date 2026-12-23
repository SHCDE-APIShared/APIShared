using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Events;

namespace APIShared.NativeSites
{
    internal sealed class Participant
    {
        internal readonly DetourGroup Group;
        internal readonly DetourRegistration Entry;
        internal readonly RegistrationKey Key;
        private int failures;
        internal Participant(DetourGroup group, DetourRegistration entry)
        {
            Group = group;
            Entry = entry;
            Key = new RegistrationKey(group.Owner, entry.Id, entry.Order);
        }

        internal object Notify(ref Invocation data, Phase phase, object state)
        {
            var handler = phase == Phase.Pre ? Entry.Pre : phase == Phase.Post ? Entry.Post : Entry.Final;
            if (handler == null) return null;
            var call = new DetourCall(Entry.Target.Signature, data, phase, state);
            try
            {
                long token = call.Token;
                object thread = call.ThreadIdentity;
                handler(ref call);
                if (token != call.Token || thread != call.ThreadIdentity || call.Signature != Entry.Target.Signature ||
                    (data.Skip && !call.WasSkipped)) throw new InvalidOperationException("Replaced invocation.");
                if (phase != Phase.Final) call.Commit(ref data, this);
                return call.State;
            }
            catch (Exception error)
            {
                int bit = 1 << (int)phase;
                if ((Volatile.Read(ref failures) & bit) == 0)
                {
                    lock (this)
                    {
                        if ((failures & bit) != 0) return null;
                        failures |= bit;
                    }
                    // Exception.Message can itself execute arbitrary consumer code.
                    try { Group.Hub.Error($"{Group.Owner}/{Entry.Id} {phase} failed: {error.Message}"); }
                    catch { Group.Hub.Error("Callback failed and its message was unavailable."); }
                }
                return null;
            }
        }
    }

    // One instance per physical entry, retained by NativeHookPublication even if Enable fails.
    internal sealed partial class DetourSite
    {
        private readonly DetourHub hub;
        internal readonly DetourTarget Target;
        internal readonly int Slot;
        private readonly IntPtr address;
        private readonly NativeHookPublicationState publication;
        [ThreadStatic] private static List<DetourSite> notifying;
        internal bool Ready => publication.IsReady;
        internal DetourSite(DetourHub owner, DetourTarget target, int slot, NativeHookPublicationState state)
        {
            hub = owner;
            Target = target;
            Slot = slot;
            publication = state;
            address = owner.Module + target.Rva;
        }

        // Capture once, including group activation. Native recursion outside callbacks is independent.
        private long Dispatch(Invocation data, int count)
        {
            var active = hub.Active;
            if (Slot >= active.Length || active[Slot].Length == 0 || notifying?.Contains(this) == true)
                return Original(ref data);

            Participant[] participants = active[Slot];
            var stack = notifying ?? (notifying = new List<DetourSite>());
            data.Initial = new DetourArguments(data, count);
            long offset = data.Pointer.ToInt64() - hub.Module.ToInt64();
            if (offset > 0 && offset < hub.ImageLength) data.ContextRva = (int)offset;
            object[] states = null;
            bool cleanup = false;
            try
            {
                stack.Add(this);
                try
                {
                    for (int i = 0; i < participants.Length; i++)
                    {
                        cleanup |= participants[i].Entry.Final != null;
                        object state = participants[i].Notify(ref data, Phase.Pre, null);
                        if (state == null) continue;
                        if (states == null) states = new object[participants.Length];
                        states[i] = state;
                    }
                }
                finally { stack.RemoveAt(stack.Count - 1); }
                if (!data.Skip)
                {
                    data.Result = data.NativeResult = Original(ref data);
                    data.Completed = true;
                }
                stack.Add(this);
                try
                {
                    for (int i = 0; i < participants.Length; i++)
                        participants[i].Notify(ref data, Phase.Post, states?[i]);
                }
                finally { stack.RemoveAt(stack.Count - 1); }
                return data.Result;
            }
            finally
            {
                if (cleanup)
                {
                    stack.Add(this);
                    try
                    {
                        for (int i = participants.Length - 1; i >= 0; i--)
                            participants[i].Notify(ref data, Phase.Final, states?[i]);
                    }
                    finally { stack.RemoveAt(stack.Count - 1); }
                }
            }
        }
    }
}
