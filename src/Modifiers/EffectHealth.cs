using System;
using System.Numerics;

namespace APIShared.Modifiers
{
    /// <summary>One living object's exact health fraction, independent of rounded display HP.
    /// Discard on replacement. Zero and full healing are authoritative.</summary>
    public sealed class EffectHealth
    {
        internal BigInteger Numerator, Denominator;
        internal int Last;
        /// <summary>Current display denominator.</summary>
        public int Maximum { get; private set; }
        /// <summary>Initialize from an observed in-range health pair.</summary>
        public EffectHealth(int current, int maximum)
        {
            if (maximum < 1 || current < 0 || current > maximum) throw new ArgumentOutOfRangeException();
            Numerator = Last = current; Denominator = Maximum = maximum;
        }
        /// <summary>Observe actual intervening damage or healing and project onto a new maximum.
        /// Repeated identical calls are idempotent. A dead object remains dead.</summary>
        public int Scale(int observed, int maximum)
        {
            if (observed < 0 || observed > Maximum || maximum <= 0) throw new ArgumentOutOfRangeException();
            if (observed == 0 || Last == 0) { Numerator = 0; Denominator = 1; }
            else if (observed != Last)
            {
                if (observed == Maximum) { Numerator = Denominator = 1; }
                else
                {
                    Numerator = Numerator * Maximum + (observed - Last) * Denominator;
                    Denominator *= Maximum;
                    if (Numerator <= 0) { Numerator = observed; Denominator = Maximum; }
                    Numerator = BigInteger.Min(Numerator, Denominator);
                    var gcd = BigInteger.GreatestCommonDivisor(Numerator, Denominator);
                    Numerator /= gcd; Denominator /= gcd;
                }
            }
            Maximum = maximum;
            Last = Numerator.IsZero ? 0 : (int)BigInteger.Max(1, (2 * Numerator * maximum + Denominator) / (2 * Denominator));
            return Last;
        }
    }
}
