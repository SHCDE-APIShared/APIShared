using System;
using System.Threading;
using APIShared.Internal;

namespace APIShared.Events
{
    // Construct continuations at registration. A call sees one immutable chain, including nested
    // finally blocks, even when a new consumer registers during the call.
    internal sealed class HookChain<T> where T : Delegate
    {
        private sealed class Entry
        {
            internal RegistrationKey Key;
            internal Func<T, T> Wrap;
        }

        private readonly T original;
        private T current;
        private Entry[] entries = Array.Empty<Entry>();
        internal HookChain(T original) { this.original = current = original; }
        internal T Current => Volatile.Read(ref current);

        internal void Add(string owner, string id, int order, Func<T, T> wrap)
        {
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id) || wrap == null)
                throw new ArgumentException("A hook requires an owner GUID, registration ID and handler.");
            lock (this)
            {
                if (OrderedRegistrations.Contains(entries, e => e.Key, owner, id))
                    throw new InvalidOperationException("Duplicate hook registration: " + owner + "/" + id);
                var added = OrderedRegistrations.WithAdded(entries,
                    new Entry { Key = new RegistrationKey(owner, id, order), Wrap = wrap }, e => e.Key);
                T next = original;
                for (int i = added.Length - 1; i >= 0; --i) next = added[i].Wrap(next);
                entries = added;
                Volatile.Write(ref current, next);
            }
        }
    }
}
