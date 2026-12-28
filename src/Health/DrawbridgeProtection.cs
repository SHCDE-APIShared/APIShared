using System;
using System.Collections.Generic;
using APIShared.Health;
using APIShared.Internal;

namespace APIShared.Modifiers
{
    /// <summary>Process-lifetime request to retain attached bridges when a stone gate survives
    /// direct damage. Any enabled request suffices. Use identical synchronized settings on all peers.</summary>
    public sealed class DrawbridgeProtection
    {
        private static readonly Dictionary<EffectKey, DrawbridgeProtection> Owners =
            new Dictionary<EffectKey, DrawbridgeProtection>();
        private bool enabled;
        private DrawbridgeProtection() { }

        /// <summary>Register once per owner during LibraryLoaded on Unity. Initially disabled.
        /// This installs only the shared direct damage site and does not request damage callbacks.</summary>
        public static bool TryRegister(EffectKey owner, out DrawbridgeProtection request, out string reason)
        {
            request = null;
            if (!UnityMainThreadDispatch.IsMainThread || !NativeInlinePatchWindow.IsOpen ||
                GameEffects.Catalog.Frozen || !HealthRuntime.IsAvailable || !owner.Valid || Owners.ContainsKey(owner))
            { reason = "Requires a unique protection owner and initialized health during startup."; return false; }
            try { DamageNative.EnsureDirect(); }
            catch (Exception ex) { reason = ex.Message; return false; }
            request = new DrawbridgeProtection();
            Owners.Add(owner, request);
            reason = string.Empty;
            return true;
        }

        /// <summary>Update this owner's request on Unity when synchronized settings change.</summary>
        public void SetEnabled(bool value)
        {
            if (!UnityMainThreadDispatch.IsMainThread) throw new InvalidOperationException("Unity thread required.");
            if (enabled == value || !DamageNative.ProtectionAvailable) return;
            DamageNative.ChangeProtection(value ? 1 : -1);
            enabled = value;
        }

        /// <summary>Diagnostic count of direct-site entries while protection was requested, across owners.</summary>
        public int Entries => DamageNative.Counter(DamageNative.Entries);

        /// <summary>Diagnostic count of early removals skipped for surviving gates, across owners.</summary>
        public int ProtectedHits => DamageNative.Counter(DamageNative.Protected);
    }
}
