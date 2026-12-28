using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace APIShared.Modifiers
{
    public sealed partial class EffectSession
    {
        private const int MaximumArchive = 8 * 1024 * 1024;
        private const int Magic = 0x31464645, ContextMagic = 0x32464645;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        internal static void WriteKey(BinaryWriter w, EffectKey key) { w.Write(key.Owner); w.Write(key.Name); }
        internal static EffectKey ReadKey(BinaryReader r) => new EffectKey(r.ReadString(), r.ReadString());
        internal static void WriteSubject(BinaryWriter w, EffectSubject? s)
        {
            w.Write(s.HasValue);
            if (!s.HasValue) return;
            var v = s.Value;
            w.Write((byte)v.Domain); w.Write(v.Id); w.Write(v.GlobalId); w.Write(v.Generation);
            WriteKey(w, v.Type); w.Write(v.Owner);
        }
        internal static EffectSubject? ReadSubject(BinaryReader r)
        {
            if (!r.ReadBoolean()) return null;
            return new EffectSubject((EffectDomain)r.ReadByte(), r.ReadInt32(), r.ReadUInt32(), r.ReadUInt32(), ReadKey(r), r.ReadInt32());
        }
        /// <summary>Capture without advancing timers. elapsedTicks is the total simulation time since
        /// the last restore, never wall time. Use -1 for an unknown interval.</summary>
        public byte[] Capture(long elapsedTicks = 0)
        {
            if (elapsedTicks < -1) throw new ArgumentOutOfRangeException(nameof(elapsedTicks));
            using (var buffer = new MemoryStream())
            using (var w = new BinaryWriter(buffer, Utf8, true))
            {
                bool contextual = Array.Exists(Instances, e => e.Target.Conditions != null);
                w.Write(contextual ? ContextMagic : Magic); w.Write(Instances.Length);
                foreach (var e in Instances)
                {
                    WriteKey(w, e.Definition); w.Write(e.Instance); WriteKey(w, e.Value); w.Write(e.Version);
                    w.Write(e.Factor); w.Write(e.Order); w.Write((byte)e.Binding); WriteSubject(w, e.Source);
                    var t = e.Target;
                    WriteSubject(w, t.Individual); w.Write((byte)(t.Domain ?? 0)); w.Write(t.Owner ?? -1);
                    w.Write(t.Type.HasValue); if (t.Type.HasValue) WriteKey(w, t.Type.Value);
                    w.Write(t.Categories.Count);
                    foreach (var category in t.Categories) WriteKey(w, category);
                    if (contextual)
                    {
                        if (t.Conditions == null) w.Write((byte)0);
                        else t.Conditions.Write(w);
                    }
                    w.Write(e.Suspended);
                    // An unrepresentable absence is unknown. The returning provider decides how to handle it.
                    long ticks = 0;
                    if (e.Suspended)
                        ticks = elapsedTicks < 0 || e.InactiveTicks < 0 || e.InactiveTicks > long.MaxValue - elapsedTicks
                            ? -1L : e.InactiveTicks + elapsedTicks;
                    w.Write(ticks);
                    w.Write(e.Data.Length); w.Write(e.Data);
                    if (buffer.Length > MaximumArchive) throw new InvalidDataException("Modifier archive too large.");
                }
                return buffer.ToArray();
            }
        }
        /// <summary>Validate into a detached session. Missing owners are suspended in single player.
        /// Strict mode rejects unavailable definitions. No callbacks run during validation.</summary>
        public static EffectSession Prepare(EffectCatalog catalog, byte[] bytes, bool strict)
        {
            if (bytes == null || bytes.Length > MaximumArchive) throw new InvalidDataException();
            using (var stream = new MemoryStream(bytes, false))
            using (var r = new BinaryReader(stream, Utf8))
            {
                int format = r.ReadInt32();
                if (format != Magic && format != ContextMagic) throw new InvalidDataException("Unknown modifier archive.");
                int count = r.ReadInt32();
                if (count < 0 || count > bytes.Length / 32) throw new InvalidDataException();
                var session = new EffectSession(catalog);
                var seen = new HashSet<(EffectKey, string)>();
                var rows = new EffectInstance[count];
                for (int i = 0; i < count; ++i)
                {
                    var definition = ReadKey(r); string instance = r.ReadString(); var value = ReadKey(r); int version = r.ReadInt32();
                    decimal factor = r.ReadDecimal(); int order = r.ReadInt32(); var binding = (EffectBinding)r.ReadByte();
                    var source = ReadSubject(r); var individual = ReadSubject(r); byte domain = r.ReadByte(); int owner = r.ReadInt32();
                    EffectKey? type = r.ReadBoolean() ? ReadKey(r) : (EffectKey?)null;
                    int size = r.ReadInt32();
                    if (size < 0 || size > (stream.Length - stream.Position) / 4 || owner < -1) throw new InvalidDataException();
                    var categories = new EffectKey[size];
                    for (int j = 0; j < size; ++j) categories[j] = ReadKey(r);
                    var target = new EffectTarget(individual, domain == 0 ? null : (EffectDomain?)domain,
                        owner == -1 ? null : (int?)owner, type, categories);
                    if (format == ContextMagic) target = target.WithContext(EffectContext.Read(r));
                    bool inactive = r.ReadBoolean(); long ticks = r.ReadInt64(); int length = r.ReadInt32();
                    if (length < 0 || length > MaximumState || length > stream.Length - stream.Position || version <= 0 ||
                        ticks < -1 || (!inactive && ticks != 0) || !seen.Add((definition, instance))) throw new InvalidDataException();
                    var data = r.ReadBytes(length);
                    if (!Valid(value, target, factor, source, binding, data)) throw new InvalidDataException();
                    bool available = catalog.Definitions.ContainsKey(definition) && catalog.Known(target) &&
                        catalog.Values.TryGetValue(value, out var schema) && schema.Version == version;
                    if (strict && !available) throw new InvalidDataException("Missing synchronized definition.");
                    rows[i] = new EffectInstance(definition, instance, value, version, target, factor, order,
                        source, binding, data, inactive || !available, ticks);
                }
                if (stream.Position != stream.Length) throw new InvalidDataException();
                Array.Sort(rows, Compare);
                catalog.Frozen = true;
                session.Instances = rows;
                return session;
            }
        }
        /// <summary>Publish only after validating the world. Existing handles remain bound.
        /// Call NotifySuspended after all participants have committed.</summary>
        public void Commit(EffectSession prepared)
        {
            if (Managed || notifying || editing || reading || prepared.Catalog != Catalog) throw new InvalidOperationException();
            Instances = prepared.Instances;
        }
        /// <summary>Replayable notification after publication. A stale confirmation is rejected.</summary>
        public void NotifySuspended()
        {
            var observers = SuspendedRestored;
            if (observers == null) return;
            foreach (var e in Instances)
                if (e.Suspended && Compatible(e))
                    foreach (Action<EffectInstance> h in observers.GetInvocationList())
                        try { h(e); } catch (Exception ex) { Report(ex); }
        }
    }
}
