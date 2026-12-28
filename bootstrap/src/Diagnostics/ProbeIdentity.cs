using APIShared.Internal;
using System;
using System.IO;
using System.Security.Cryptography;

namespace APIShared.DependencyBootstrap
{
    internal static class ProbeIdentity
    {
        internal static string Hash(string path)
        {
            using (var stream = RuntimeFile.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }
    }
}
