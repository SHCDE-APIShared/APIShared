using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace APIShared.Modifiers
{
    /// <summary>Additional coordinates of a transaction. Numeric values are part of the save format.</summary>
    public enum EffectAxis : byte
    {
        /// <summary>Good being traded or consumed.</summary>
        Good = 1,
        /// <summary>Construction or repair material.</summary>
        Material = 2,
        /// <summary>Good manufactured by the producer.</summary>
        Output = 3,
        /// <summary>Other party, such as the attacker captured at launch for an incoming hit.</summary>
        Opponent = 4,
        /// <summary>Logical type of the recruiting building.</summary>
        RecruitmentSite = 5,
        /// <summary>Direction of a market transaction.</summary>
        Trade = 6
    }

    /// <summary>Immutable intersection of transaction coordinates. Build with one coordinate
    /// and chain And. Actual contexts supply exact keys only. A requirement may instead
    /// name a registered category. A missing coordinate cannot match a requirement.</summary>
    public sealed class EffectContext
    {
        private readonly (EffectAxis axis, EffectKey key, bool category)[] terms;

        /// <summary>Stable market purchase direction.</summary>
        public static readonly EffectKey Buy = new EffectKey("APIShared", "trade/buy");
        /// <summary>Stable market sale direction.</summary>
        public static readonly EffectKey Sell = new EffectKey("APIShared", "trade/sell");

        /// <summary>Create one exact coordinate or a category requirement.</summary>
        public EffectContext(EffectAxis axis, EffectKey key, bool category = false)
            : this(new[] { (axis, key, category) }) { }

        private EffectContext((EffectAxis axis, EffectKey key, bool category)[] items)
        {
            for (int i = 0; i < items.Length; i++)
            {
                var term = items[i];
                if (term.axis < EffectAxis.Good || term.axis > EffectAxis.Trade || !term.key.Valid ||
                    (i > 0 && items[i - 1].axis >= term.axis))
                    throw new ArgumentException("Expected unique transaction axes and valid keys.");
            }
            terms = items;
        }

        /// <summary>Return a new intersection. Duplicate axes are invalid.</summary>
        public EffectContext And(EffectAxis axis, EffectKey key, bool category = false) =>
            new EffectContext(terms.Concat(new[] { (axis, key, category) }).OrderBy(t => t.Item1).ToArray());

        /// <summary>Inspect one coordinate. Returns false if omitted.</summary>
        public bool TryGet(EffectAxis axis, out EffectKey key, out bool category)
        {
            foreach (var t in terms)
                if (t.axis == axis) { key = t.key; category = t.category; return true; }
            key = default; category = false; return false;
        }

        internal bool IsMarketFilter()
        {
            foreach (var t in terms)
                if (t.axis != EffectAxis.Good && (t.axis != EffectAxis.Trade || t.category ||
                    (!t.key.Equals(Buy) && !t.key.Equals(Sell)))) return false;
            return true;
        }

        internal bool Only(EffectAxis axis) => terms.Length == 1 && terms[0].axis == axis;

        internal bool Known(Dictionary<EffectKey, bool> categories) =>
            terms.All(t => !t.category || categories.ContainsKey(t.key));

        internal bool Accepts(EffectCatalog catalog, EffectContext actual)
        {
            if (actual == null) return false;
            foreach (var term in terms)
                if (!actual.TryGet(term.axis, out var key, out bool category) || category ||
                    !(term.category ? catalog.Contains(term.key, key) : term.key.Equals(key))) return false;
            return true;
        }

        internal void ValidateActual()
        {
            foreach (var t in terms) if (t.category) throw new ArgumentException("Supply concrete transaction keys.");
        }

        internal void Write(BinaryWriter w)
        {
            w.Write((byte)terms.Length);
            foreach (var t in terms)
            {
                w.Write((byte)t.axis); EffectSession.WriteKey(w, t.key); w.Write(t.category);
            }
        }

        internal static EffectContext Read(BinaryReader r)
        {
            int count = r.ReadByte();
            if (count == 0) return null;
            if (count > (int)EffectAxis.Trade) throw new InvalidDataException("Too many transaction axes.");
            var items = new (EffectAxis, EffectKey, bool)[count];
            for (int i = 0; i < count; i++)
            {
                var axis = (EffectAxis)r.ReadByte();
                var key = EffectSession.ReadKey(r);
                byte category = r.ReadByte();
                if (category > 1) throw new InvalidDataException("Invalid category flag.");
                items[i] = (axis, key, category == 1);
            }
            return new EffectContext(items);
        }
    }
}
