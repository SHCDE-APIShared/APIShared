using System;

namespace APIShared.NativeSites
{
    /// <summary>Exact Win64 Cdecl adapters. The native context pointer always passes through unchanged.</summary>
    public enum DetourSignature
    {
        /// <summary>int (IntPtr, int, int, int).</summary>
        Int32PointerThreeInt32 = 0,
        /// <summary>void (IntPtr, int).</summary>
        VoidPointerInt32 = 1,
        /// <summary>int (IntPtr, int).</summary>
        Int32PointerInt32 = 2,
        /// <summary>void (IntPtr, int, int).</summary>
        VoidPointerTwoInt32 = 3,
        /// <summary>int (IntPtr, int, int).</summary>
        Int32PointerTwoInt32 = 4,
        /// <summary>void (IntPtr).</summary>
        VoidPointer = 5,
        /// <summary>void ().</summary>
        Void = 6,
        /// <summary>void (IntPtr, int, int, int).</summary>
        VoidPointerThreeInt32 = 7,
        /// <summary>void (IntPtr, int, int, byte).</summary>
        VoidPointerTwoInt32Byte = 8,
        /// <summary>byte (IntPtr, int, byte).</summary>
        BytePointerInt32Byte = 9,
        /// <summary>byte (IntPtr, int).</summary>
        BytePointerInt32 = 10,
        /// <summary>void (int, int, int).</summary>
        VoidThreeInt32 = 11,
        /// <summary>void (IntPtr, int, int, IntPtr, IntPtr).</summary>
        VoidPointerTwoInt32TwoPointers = 12,
        /// <summary>long (IntPtr, int, uint, uint, int).</summary>
        Int64PointerInt32TwoUInt32Int32 = 13,
        /// <summary>void (IntPtr, int, int, short, int).</summary>
        VoidPointerTwoInt32Int16Int32 = 14,
        /// <summary>int (IntPtr, int, int, int, int).</summary>
        Int32PointerFourInt32 = 15
    }

    /// <summary>Numeric arguments in declaration order, excluding pointers. Indexing starts at one.</summary>
    public readonly struct DetourArguments
    {
        private readonly long first, second, third, fourth;
        internal DetourArguments(in Invocation data, int count)
        {
            Count = count;
            first = data.First;
            second = data.Second;
            third = data.Third;
            fourth = data.Fourth;
        }
        /// <summary>Number of numeric arguments, excluding context and opaque pointers.</summary>
        public int Count { get; }
        /// <summary>Read a numeric value without narrowing unsigned arguments.</summary>
        public long this[int index] => index > Count ? throw new ArgumentOutOfRangeException(nameof(index)) :
            index switch
            {
                1 => first, 2 => second, 3 => third, 4 => fourth,
                _ => throw new ArgumentOutOfRangeException(nameof(index))
            };
    }

    /// <summary>Consumer-audited function entry in CrusaderDE.dll. Supply exactly the complete
    /// instructions displaced by the Indirect detour. The caller must verify ABI, entry boundaries,
    /// incoming branches, lifetime and simulation policy for the specified image.</summary>
    public sealed class DetourTarget
    {
        internal readonly byte[] Bytes;
        /// <summary>Audited DLL SHA-256, uppercase hex.</summary>
        public string ImageSha256 { get; }
        /// <summary>Audited module-relative entry offset.</summary>
        public int Rva { get; }
        /// <summary>Exact parameter and result layout.</summary>
        public DetourSignature Signature { get; }
        /// <summary>Copies the original entry bytes. The target must belong to the supplied image.</summary>
        public DetourTarget(string imageSha256, int rva, byte[] original, DetourSignature signature)
        {
            if (imageSha256 == null || imageSha256.Length != 64 || !Array.TrueForAll(imageSha256.ToCharArray(), Uri.IsHexDigit))
                throw new ArgumentException("Expected SHA-256 hex.", nameof(imageSha256));
            if (original == null || original.Length < 6 || original.Length > 20)
                throw new ArgumentException("Supply the exact Indirect displacement.", nameof(original));
            if (rva <= 0 || rva > int.MaxValue - original.Length) throw new ArgumentOutOfRangeException(nameof(rva));
            if (!Enum.IsDefined(typeof(DetourSignature), signature)) throw new ArgumentOutOfRangeException(nameof(signature));
            Bytes = (byte[])original.Clone();
            Rva = rva;
            ImageSha256 = imageSha256.ToUpperInvariant();
            Signature = signature;
        }
    }

    /// <summary>One synchronous callback view. Writes are committed only on successful return.
    /// State belongs to this participant's Pre/Post pair. A veto survives subsequent callbacks.</summary>
    public struct DetourCall
    {
        [ThreadStatic] private static long sequence;
        // A per-thread identity avoids a contended global counter and survives managed ID reuse.
        [ThreadStatic] private static object identity;
        internal readonly long Token;
        internal readonly object ThreadIdentity;
        private Invocation data;
        private object state;
        private readonly int contextRva;
        /// <summary>Exact parameter and result layout.</summary>
        public DetourSignature Signature { get; }
        /// <summary>True in Post and final cleanup.</summary>
        public bool IsPost { get; }
        /// <summary>Read-only cleanup phase in reverse participant order.</summary>
        public bool IsFinal { get; }
        /// <summary>True once a callback has vetoed the original.</summary>
        public bool WasSkipped => data.Skip;
        /// <summary>First participant to veto, or null. Later replacements preserve this attribution.</summary>
        public string VetoOwner => data.VetoOwner;
        /// <summary>Registration ID of the first veto, or null.</summary>
        public string VetoId => data.VetoId;
        /// <summary>True only after the native function returned normally, including void.</summary>
        public bool OriginalCompleted => data.Completed;
        /// <summary>Unmodified numeric arguments on entry.</summary>
        public DetourArguments OriginalArguments { get; }
        /// <summary>Current numeric values. In Post and cleanup these are the final Pre values.</summary>
        public DetourArguments Arguments => new DetourArguments(data, OriginalArguments.Count);
        /// <summary>Values actually passed to the completed original, or null after veto or failure.</summary>
        public DetourArguments? PassedArguments => data.Completed ? Arguments : (DetourArguments?)null;
        /// <summary>Unmodified native result. Null for void, before return, on failure or veto.</summary>
        public long? OriginalResult => data.Completed && HasResult ? data.NativeResult : (long?)null;
        /// <summary>Whether the original context pointer is non-null.</summary>
        public bool HasContext { get; }
        /// <summary>Compare the context to an audited manager at a positive module RVA. Never dereferences it.</summary>
        public bool MatchesContextRva(int managerRva) => managerRva > 0 && contextRva == managerRva;
        /// <summary>First numeric argument, writable during Pre.</summary>
        public int First { get => ReadInt(1); set => SetArgument(1, value); }
        /// <summary>Second numeric argument. Use Arguments for unsigned values above Int32.MaxValue.</summary>
        public int Second { get => ReadInt(2); set => SetArgument(2, value); }
        /// <summary>Third numeric argument. Use Arguments for unsigned values above Int32.MaxValue.</summary>
        public int Third { get => ReadInt(3); set => SetArgument(3, value); }
        /// <summary>Fourth numeric argument of four-number signatures.</summary>
        public int Fourth { get => ReadInt(4); set => SetArgument(4, value); }
        private int ReadInt(int index)
        {
            if (index > OriginalArguments.Count) throw new InvalidOperationException("Argument absent.");
            return checked((int)Arguments[index]);
        }
        /// <summary>Change one numeric argument during Pre. Out-of-range values are rejected before assignment.</summary>
        public void SetArgument(int index, long value)
        {
            Pre();
            if (index < 1 || index > OriginalArguments.Count) throw new InvalidOperationException("Argument absent.");
            checked
            {
                if (Signature == DetourSignature.Int64PointerInt32TwoUInt32Int32 && (index == 2 || index == 3))
                    value = (uint)value;
                else if (Signature == DetourSignature.BytePointerInt32Byte && index == 2 ||
                         Signature == DetourSignature.VoidPointerTwoInt32Byte && index == 3)
                    value = (byte)value;
                else if (Signature == DetourSignature.VoidPointerTwoInt32Int16Int32 && index == 3)
                    value = (short)value;
                else value = (int)value;
            }
            switch (index)
            {
                case 1: data.First = value; break;
                case 2: data.Second = value; break;
                case 3: data.Third = value; break;
                case 4: data.Fourth = value; break;
            }
        }
        /// <summary>Private state from a successful Pre to the paired Post and cleanup.</summary>
        public object State { get => state; set { Pre(); state = value; } }
        /// <summary>Checked Int32 view of the current result. Use WideResult for Int64.</summary>
        public int Result { get => checked((int)WideResult); set => WideResult = value; }
        /// <summary>Current result after a veto or completed original. Cleanup is read-only.</summary>
        public long WideResult
        {
            get { RequireResult(); return data.Result; }
            set { RequireResult(); if (IsFinal) throw new InvalidOperationException("Cleanup is read-only."); data.Result = Check(value); }
        }
        /// <summary>Skip the original with a replacement result during Pre.</summary>
        public void SkipWithResult(int replacement) => SkipWithWideResult(replacement);
        /// <summary>Skip a returning function, checking the replacement against the native return type.</summary>
        public void SkipWithWideResult(long replacement)
        {
            Pre();
            data.Result = Check(replacement);
            data.Skip = true;
        }
        /// <summary>Skip a void function during Pre.</summary>
        public void Skip()
        {
            Pre();
            if (HasResult) throw new InvalidOperationException("Use SkipWithResult.");
            data.Skip = true;
        }

        private void Pre() { if (IsPost) throw new InvalidOperationException("Pre only."); }
        private bool HasResult => Signature switch
        {
            DetourSignature.Int32PointerThreeInt32 => true,
            DetourSignature.Int32PointerInt32 => true,
            DetourSignature.Int32PointerTwoInt32 => true,
            DetourSignature.BytePointerInt32Byte => true,
            DetourSignature.BytePointerInt32 => true,
            DetourSignature.Int64PointerInt32TwoUInt32Int32 => true,
            DetourSignature.Int32PointerFourInt32 => true,
            _ => false
        };
        private long Check(long value)
        {
            if (!HasResult) throw new InvalidOperationException("Void signature.");
            return Signature switch
            {
                DetourSignature.Int64PointerInt32TwoUInt32Int32 => value,
                DetourSignature.BytePointerInt32 or DetourSignature.BytePointerInt32Byte => checked((byte)value),
                _ => checked((int)value)
            };
        }
        private void RequireResult()
        {
            if (!HasResult || (!data.Completed && !data.Skip)) throw new InvalidOperationException("No result.");
        }
        internal DetourCall(DetourSignature signature, in Invocation invocation, Phase phase, object privateState)
        {
            Token = unchecked(++sequence);
            ThreadIdentity = identity ?? (identity = new object());
            Signature = signature;
            IsPost = phase != Phase.Pre;
            IsFinal = phase == Phase.Final;
            HasContext = invocation.Pointer != IntPtr.Zero;
            contextRva = invocation.ContextRva;
            OriginalArguments = invocation.Initial;
            data = invocation;
            // Do not retain native addresses in consumer copies.
            data.Pointer = data.ThirdPointer = data.FourthPointer = IntPtr.Zero;
            state = privateState;
        }
        internal void Commit(ref Invocation target, Participant participant)
        {
            target.First = data.First;
            target.Second = data.Second;
            target.Third = data.Third;
            target.Fourth = data.Fourth;
            target.Result = data.Result;
            if (data.Skip && !target.Skip)
            {
                target.Skip = true;
                target.VetoOwner = participant.Group.Owner;
                target.VetoId = participant.Entry.Id;
            }
        }
    }

    /// <summary>Mutate the supplied value synchronously. Copies have no effect after return.
    /// Replacing the complete value with another invocation is invalid.</summary>
    public delegate void DetourCallback(ref DetourCall call);

    internal enum Phase { Pre, Post, Final }

    internal struct Invocation
    {
        internal IntPtr Pointer, ThirdPointer, FourthPointer;
        internal int ContextRva;
        internal DetourArguments Initial;
        internal long First, Second, Third, Fourth, Result, NativeResult;
        internal bool Skip, Completed;
        internal string VetoOwner, VetoId;
    }

    /// <summary>Process-lifetime callbacks on the native caller thread. Both phases run in
    /// ascending order, then ordinal owner and owner-local ID. Reentry from a callback at
    /// the same site bypasses notifications. Managed callback failures discard context edits
    /// only, never side effects. Keep gameplay decisions deterministic across peers.</summary>
    public sealed class DetourRegistration
    {
        /// <summary>Audited entry requested by this participant.</summary>
        public DetourTarget Target { get; }
        /// <summary>Stable registration ID unique within the owning mod.</summary>
        public string Id { get; }
        /// <summary>Lower values run earlier in both phases.</summary>
        public int Order { get; }
        internal readonly DetourCallback Pre, Post, Final;
        /// <summary>At least one callback is required. Post also runs after a veto or failed Pre.</summary>
        public DetourRegistration(DetourTarget target, string id, DetourCallback pre, DetourCallback post, int order = 0)
            : this(target, id, pre, post, order, null) { }

        /// <summary>Optional read-only cleanup runs in reverse order even after veto or managed failure.
        /// State is null when Pre failed. Cleanup cannot undo external side effects automatically.</summary>
        public DetourRegistration(DetourTarget target, string id, DetourCallback pre, DetourCallback post,
            int order, DetourCallback cleanup)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Missing registration ID.");
            if (pre == null && post == null && cleanup == null) throw new ArgumentException("At least one callback required.");
            Target = target ?? throw new ArgumentNullException(nameof(target));
            Id = id;
            Order = order;
            Pre = pre;
            Post = post;
            Final = cleanup;
        }
    }

    /// <summary>One logical switch for all sites. Changes affect subsequent invocations only.
    /// Does not release code or registrations. Initially enabled on successful registration.</summary>
    public sealed class DetourGroup
    {
        internal readonly DetourHub Hub;
        internal readonly string Owner, Id;
        internal bool Active;
        internal DetourGroup(DetourHub hub, string owner, string id) { Hub = hub; Owner = owner; Id = id; }
        /// <summary>Whether this participant or group is logically enabled.</summary>
        public bool Enabled { get { lock (Hub.Sync) return Active; } }
        /// <summary>Atomically switch all group members for future calls. Safe on any thread.</summary>
        public void SetEnabled(bool enabled) => Hub.SetEnabled(this, enabled);
    }

    /// <summary>Immutable point-in-time view. Installed describes the physical site,
    /// Enabled this participant. A refusal never confers ownership.</summary>
    public sealed class DetourStatus
    {
        /// <summary>BepInEx owner GUID.</summary>
        public string Owner { get; }
        /// <summary>Owner-local feature group ID.</summary>
        public string Group { get; }
        /// <summary>Stable registration ID unique within the owning mod.</summary>
        public string Id { get; }
        /// <summary>Lower values run earlier in both phases.</summary>
        public int Order { get; }
        /// <summary>Module offset, zero for refusals without a target.</summary>
        public int Rva { get; }
        /// <summary>Exact layout, only meaningful when Rva is nonzero.</summary>
        public DetourSignature Signature { get; }
        /// <summary>A validated shared entry exists at this RVA at snapshot or refusal time.</summary>
        public bool Installed { get; }
        /// <summary>Whether this participant or group is logically enabled.</summary>
        public bool Enabled { get; }
        /// <summary>Registration failure, or empty for a successful registration.</summary>
        public string Reason { get; }
        /// <summary>Number of configured phases for this registration.</summary>
        public int Callbacks { get; }
        internal DetourStatus(Participant item, bool installed, string reason)
            : this(item.Group.Owner, item.Group.Id, item.Entry, installed, reason) => Enabled = item.Group.Active;

        internal DetourStatus(string owner, string group, DetourRegistration entry, bool installed, string reason)
        {
            Owner = owner ?? string.Empty;
            Group = group ?? string.Empty;
            Id = entry?.Id ?? string.Empty;
            Order = entry?.Order ?? 0;
            Rva = entry?.Target.Rva ?? 0;
            Signature = entry?.Target.Signature ?? default;
            Callbacks = (entry?.Pre != null ? 1 : 0) + (entry?.Post != null ? 1 : 0) + (entry?.Final != null ? 1 : 0);
            Installed = installed;
            Reason = reason;
        }
        /// <summary>Format this participant for diagnostic output.</summary>
        public override string ToString() =>
            $"0x{Rva:X} {Signature} {Owner}/{Group}/{Id} order={Order} installed={Installed} enabled={Enabled} {Reason}";
    }
}
