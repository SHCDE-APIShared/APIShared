using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using APIShared.Internal;

namespace APIShared.DependencyBootstrap
{
    // This contract is compiled into the independent bootstrap and the offline tests.
    // Paths are constants, never taken from a package-supplied manifest.
    internal sealed class PairContract
    {
        internal const string RuntimePath = "BepInEx/plugins/APIShared_Serp/APIShared.dll";
        internal const string ContentPath = "BepInEx/plugins/APIShared_Serp/APIShared.Content.dll";
        internal const string BootstrapPath = "BepInEx/patchers/APIShared.DependencyBootstrap.dll";
        internal const string ManifestPath = "BepInEx/plugins/APIShared_Serp/dependency-bootstrap-pair.json";
        internal string Root, RuntimeHash, BootstrapHash, Version, ContentHash;
        private string manifestHash;
        internal static string SafePath(string root, string relative)
        {
            if (relative != RuntimePath && relative != BootstrapPath && relative != ManifestPath && relative != ContentPath)
                throw new InvalidDataException("Unknown pair path");
            string path = RuntimeFile.FullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(RuntimeFile.FullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Pair path escaped root");
            for (string part = path; part != null; part = RuntimeFile.Parent(part))
                if ((RuntimeFile.Exists(part) || RuntimeDirectory.Exists(part)) && (RuntimeFile.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked pair path");
            return path;
        }
        internal static string Hash(string path) => ProbeIdentity.Hash(path).ToLowerInvariant();
        internal static bool HasRuntimeDirectory(string root)
        {
            string directory = RuntimeFile.Parent(SafePath(root, RuntimePath));
            try
            {
                if ((RuntimeFile.GetAttributes(directory) & FileAttributes.Directory) == 0)
                    throw new InvalidDataException("APIShared plugin path is not a directory");
                return true;
            }
            catch (DirectoryNotFoundException) { return false; }
            catch (FileNotFoundException) { return false; }
            // Access failures and linked paths are not proof of removal.
        }
        internal static PairContract Read(string root)
        {
            string manifest = SafePath(root, ManifestPath);
            string originalHash = Hash(manifest);
            var json = DependencyFreeJson.Parse(RuntimeFile.ReadAllText(manifest)) as Dictionary<string, object>;
            string[] fields = { "Schema", "Guid", "Version", "RuntimeSHA256", "BootstrapSHA256" };
            if (json == null || json.Count != fields.Length + (json.ContainsKey("ContentSHA256") ? 1 : 0) || fields.Any(f => !json.ContainsKey(f)) ||
                !(json["Schema"] is int schema) || schema != 1 || (json["Guid"] as string) != "APIShared_Serp")
                throw new InvalidDataException("Invalid bootstrap pair schema");
            string version = json["Version"] as string;
            if (!System.Version.TryParse(version, out _)) throw new InvalidDataException("Invalid pair version");
            var pair = new PairContract { manifestHash = originalHash, Root = RuntimeFile.FullPath(root), Version = version,
                RuntimeHash = Digest(json["RuntimeSHA256"]), BootstrapHash = Digest(json["BootstrapSHA256"]),
                ContentHash = json.TryGetValue("ContentSHA256", out var content) ? Digest(content) : null };
            pair.VerifyFiles();
            return pair;
        }
        private static string Digest(object value)
        {
            string text = value as string;
            if (text == null || text.Length != 64 || text.Any(c => !(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')))
                throw new InvalidDataException("Invalid pair hash");
            return text;
        }
        internal void VerifyFiles()
        {
            if (Hash(SafePath(Root, ManifestPath)) != manifestHash || Hash(SafePath(Root, RuntimePath)) != RuntimeHash || Hash(SafePath(Root, BootstrapPath)) != BootstrapHash)
                throw new InvalidDataException("Incomplete or mixed bootstrap pair");
            string contentPath = SafePath(Root, ContentPath);
            // Historical packages had no Content assembly. New packages attest its exact bytes;
            // neither an unclaimed extra assembly nor a missing/hash-mismatched one is accepted.
            if (ContentHash == null ? RuntimeFile.Exists(contentPath) : Hash(contentPath) != ContentHash)
                throw new InvalidDataException("Incomplete or mixed Content assembly");
        }
        internal bool MatchesSelected(string guid, string version, string location)
        {
            try
            {
                VerifyFiles();
                return guid == "APIShared_Serp" && System.Version.Parse(version).Equals(System.Version.Parse(Version)) &&
                    string.Equals(RuntimeFile.FullPath(location), SafePath(Root, RuntimePath), StringComparison.OrdinalIgnoreCase) && Hash(location) == RuntimeHash;
            }
            catch { return false; }
        }
        internal void VerifyBootstrap(string loadedLocation, int instances, bool probePresent)
        {
            VerifyFiles();
            if (instances != 1 || probePresent || !string.Equals(RuntimeFile.FullPath(loadedLocation), SafePath(Root, BootstrapPath), StringComparison.OrdinalIgnoreCase) || Hash(loadedLocation) != BootstrapHash)
                throw new InvalidDataException("Bootstrap ownership or loaded identity mismatch");
        }
    }
}
