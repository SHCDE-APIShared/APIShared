using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;

namespace APIShared.DependencyBootstrap
{
    // BepInEx runs Finish before opening any plugin files.
    public static class DependencyBootstrapPatcher
    {
        private static bool finished;

        public static IEnumerable<string> TargetDLLs => new string[0];

        public static void Patch(AssemblyDefinition assembly) { }

        public static void Finish()
        {
            if (finished) return;
            finished = true;
            try
            {
                bool enabled = !File.Exists(Path.Combine(BepInEx.Paths.ConfigPath, "APIShared.DependencyBootstrap.disabled"));
                // Recovery also runs when the companion was disabled or its runtime removed.
                WorkshopInstallPass.Run(BepInEx.Paths.GameRootPath, enabled);
            }
            catch (Exception ex) { ProbeTrace.Error("Finish " + ex); }
        }
    }
}
