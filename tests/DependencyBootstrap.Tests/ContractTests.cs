using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace APIShared.DependencyBootstrap
{
    internal static class Launcher
    {
        // Only this isolated desktop test process installs a resolver. Runtime code never does.
        private static string game;
        public static int Main(string[] args)
        {
            game = args[0];
            AppDomain.CurrentDomain.AssemblyResolve += ResolveTestDependency;
            try { Run(args); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        private static Assembly ResolveTestDependency(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string directory in new[] { "BepInEx/core", "Stronghold Crusader Definitive Edition_Data/Managed", "BepInEx/plugins/000shcdese" })
            {
                string path = Path.Combine(game, directory, name);
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
            return null;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Run(string[] args)
        {
            if (args.Length == 3 && args[1] == "pair") { PairContract.Read(args[2]); Console.WriteLine("PASS: built pair validated by runtime contract"); return; }
            PairTests.Run();
        }
    }
}
