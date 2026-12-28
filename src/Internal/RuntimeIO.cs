// Keep normal paths in manifests, APIs and diagnostics. Only Win32 receives extended names.
// Shared by the runtime, bootstrap and standalone tools, including Unity's legacy Mono.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace APIShared.Internal
{
    internal static class RuntimeFile
    {
        internal static readonly bool Windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        internal static bool Long(string path) => Windows && !string.IsNullOrEmpty(path) &&
            (path.Length >= 248 || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
             (!Path.IsPathRooted(path) && Environment.CurrentDirectory.Length + 1 + path.Length >= 248));

        internal static string FullPath(string path)
        {
            if (!Long(path)) return Path.GetFullPath(path);
            if (path.IndexOf('\0') >= 0) throw new ArgumentException("Invalid path.", nameof(path));
            path = path.Replace('/', '\\');
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path.Substring(8);
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path.Substring(4);
            var buffer = new StringBuilder(32768);
            uint count = GetFullPathNameW(path, (uint)buffer.Capacity, buffer, IntPtr.Zero);
            if (count == 0) throw Error(path);
            if (count >= buffer.Capacity) throw new PathTooLongException(path);
            return buffer.ToString();
        }

        internal static string Parent(string path)
        {
            if (!Long(path)) return Path.GetDirectoryName(path);
            int separator = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
            if (separator < 0) return string.Empty;
            if (separator == 2 && path[1] == ':') return path.Substring(0, 3);
            return path.Substring(0, separator);
        }

        internal static string Native(string path)
        {
            string full = FullPath(path).Replace('/', '\\');
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }

        internal static Exception Error(string path, int code = 0)
        {
            if (code == 0) code = Marshal.GetLastWin32Error();
            var cause = new Win32Exception(code);
            string message = cause.Message + " [" + path + "]";
            switch (code)
            {
                case 2: return new FileNotFoundException(message, path);
                case 3: return new DirectoryNotFoundException(message);
                case 5: return new UnauthorizedAccessException(message, cause);
                case 206: return new PathTooLongException(message);
                default: return new IOException(message, unchecked((int)0x80070000) | code);
            }
        }

        // On Mono an existing SafeFileHandle may be borrowed. Dispose it on both runtimes.
        private sealed class OwnedStream : FileStream
        {
            private readonly SafeFileHandle owned;
            internal OwnedStream(SafeFileHandle handle, FileAccess access, int size) : base(handle, access, size, false) { owned = handle; }
            protected override void Dispose(bool disposing)
            {
                try { base.Dispose(disposing); }
                finally { if (disposing) owned?.Dispose(); }
            }
        }

        internal static FileStream Stream(string path, FileMode mode, FileAccess access, FileShare share,
            int bufferSize = 4096, FileOptions options = FileOptions.None)
        {
            if (!Long(path)) return new FileStream(path, mode, access, share, bufferSize, options);
            uint rights = ((access & FileAccess.Read) != 0 ? 0x80000000u : 0) |
                          ((access & FileAccess.Write) != 0 ? 0x40000000u : 0);
            if ((options & FileOptions.DeleteOnClose) != 0) rights |= 0x10000;
            var handle = CreateFileW(Native(path), rights, (uint)share, IntPtr.Zero,
                (uint)(mode == FileMode.Append ? FileMode.OpenOrCreate : mode), (uint)options, IntPtr.Zero);
            if (handle.IsInvalid) throw Error(path);
            try
            {
                var stream = new OwnedStream(handle, access, bufferSize);
                if (mode == FileMode.Append) stream.Seek(0, SeekOrigin.End);
                return stream;
            }
            catch { handle.Dispose(); throw; }
        }

        internal static FileStream Open(string path, FileMode mode, FileAccess access, FileShare share) => Stream(path, mode, access, share);
        internal static FileStream OpenRead(string path) => Stream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        internal static FileStream Create(string path) => Stream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        internal static StreamReader OpenText(string path) => new StreamReader(OpenRead(path));
        internal static string ReadAllText(string path, Encoding encoding = null)
        {
            using (var reader = new StreamReader(OpenRead(path), encoding ?? Encoding.UTF8, true)) return reader.ReadToEnd();
        }
        internal static string[] ReadAllLines(string path, Encoding encoding = null)
        {
            var lines = new List<string>();
            using (var reader = new StreamReader(OpenRead(path), encoding ?? Encoding.UTF8, true))
            {
                string line;
                while ((line = reader.ReadLine()) != null) lines.Add(line);
            }
            return lines.ToArray();
        }
        internal static byte[] ReadAllBytes(string path)
        {
            using (var stream = OpenRead(path))
            {
                var bytes = new byte[checked((int)stream.Length)];
                int count;
                for (int offset = 0; offset < bytes.Length; offset += count)
                {
                    count = stream.Read(bytes, offset, bytes.Length - offset);
                    if (count == 0) throw new EndOfStreamException(path);
                }
                return bytes;
            }
        }
        internal static void WriteAllBytes(string path, byte[] bytes)
        {
            using (var stream = Stream(path, FileMode.Create, FileAccess.Write, FileShare.Read)) stream.Write(bytes, 0, bytes.Length);
        }
        internal static void WriteAllText(string path, string contents, Encoding encoding = null) => Write(path, contents, encoding, FileMode.Create);
        internal static void AppendAllText(string path, string contents, Encoding encoding = null) => Write(path, contents, encoding, FileMode.Append);
        private static void Write(string path, string contents, Encoding encoding, FileMode mode)
        {
            using (var stream = Stream(path, mode, FileAccess.Write, FileShare.Read))
            using (var writer = new StreamWriter(stream, encoding ?? new UTF8Encoding(false, true))) writer.Write(contents);
        }

        internal static bool Exists(string path) => Exists(path, false);
        internal static bool Exists(string path, bool directory)
        {
            try
            {
                if (!Long(path)) return directory ? Directory.Exists(path) : File.Exists(path);
                uint flags = GetFileAttributesW(Native(path));
                return flags != uint.MaxValue && ((flags & 16) != 0) == directory;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException) { return false; }
        }
        internal static FileAttributes GetAttributes(string path)
        {
            if (!Long(path)) return File.GetAttributes(path);
            uint flags = GetFileAttributesW(Native(path));
            if (flags == uint.MaxValue) throw Error(path);
            return (FileAttributes)flags;
        }
        internal static void SetAttributes(string path, FileAttributes attributes)
        {
            if (!Long(path)) File.SetAttributes(path, attributes);
            else if (!SetFileAttributesW(Native(path), (uint)attributes)) throw Error(path);
        }
        internal static void Delete(string path)
        {
            if (!Long(path)) File.Delete(path);
            else if (!DeleteFileW(Native(path)))
            {
                int code = Marshal.GetLastWin32Error();
                if (code != 2) throw Error(path, code);
            }
        }
        internal static void Move(string source, string destination)
        {
            if (!Long(source) && !Long(destination)) File.Move(source, destination);
            else if (!MoveFileW(Native(source), Native(destination))) throw Error(source + " -> " + destination);
        }
        internal static void Replace(string source, string destination, string backup)
        {
            if (!Long(source) && !Long(destination) && !Long(backup)) File.Replace(source, destination, backup);
            else if (!ReplaceFileW(Native(destination), Native(source), backup == null ? null : Native(backup), 0, IntPtr.Zero, IntPtr.Zero)) throw Error(destination);
        }
        internal static void Copy(string source, string destination, bool overwrite = false)
        {
            if (!Long(source) && !Long(destination)) File.Copy(source, destination, overwrite);
            else if (!CopyFileW(Native(source), Native(destination), !overwrite)) throw Error(destination);
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Metadata
        {
            internal uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WrittenLow, WrittenHigh, SizeHigh, SizeLow;
            internal DateTime Created => DateTime.FromFileTimeUtc(((long)CreatedHigh << 32) | CreatedLow);
            internal DateTime Written => DateTime.FromFileTimeUtc(((long)WrittenHigh << 32) | WrittenLow);
        }
        internal static Metadata Stat(string path)
        {
            if (!GetFileAttributesExW(Native(path), 0, out Metadata data)) throw Error(path);
            return data;
        }
        internal static DateTime GetLastWriteTimeUtc(string path) => Long(path) ? Stat(path).Written : File.GetLastWriteTimeUtc(path);
        internal static void SetLastWriteTimeUtc(string path, DateTime value)
        {
            if (!Long(path)) { File.SetLastWriteTimeUtc(path, value); return; }
            long time = value.ToFileTimeUtc();
            using (var handle = CreateFileW(Native(path), 256, 7, IntPtr.Zero, 3, 0, IntPtr.Zero))
                if (handle.IsInvalid || !SetFileTime(handle, IntPtr.Zero, IntPtr.Zero, ref time)) throw Error(path);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFullPathNameW(string path, uint capacity, StringBuilder buffer, IntPtr part);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFileAttributesW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool SetFileAttributesW(string path, uint attributes);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileAttributesExW(string path, int level, out Metadata data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool SetFileTime(SafeFileHandle file, IntPtr creation, IntPtr access, ref long write);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteFileW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool MoveFileW(string source, string destination);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CopyFileW(string source, string destination, bool failIfExists);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool ReplaceFileW(string destination, string source, string backup, uint flags, IntPtr exclude, IntPtr reserved);
    }

    internal sealed class RuntimeFileInfo
    {
        internal string FullName { get; }
        private readonly FileInfo standard;
        private RuntimeFile.Metadata? metadata;
        private RuntimeFile.Metadata Data => metadata ?? (metadata = RuntimeFile.Stat(FullName)).Value;
        internal RuntimeFileInfo(string path)
        {
            FullName = RuntimeFile.FullPath(path);
            if (!RuntimeFile.Long(FullName)) standard = new FileInfo(FullName);
        }
        internal bool Exists => RuntimeFile.Exists(FullName);
        internal long Length => standard?.Length ?? (((long)Data.SizeHigh << 32) | Data.SizeLow);
        internal DateTime CreationTimeUtc => standard?.CreationTimeUtc ?? Data.Created;
        internal DateTime LastWriteTimeUtc => standard?.LastWriteTimeUtc ?? Data.Written;
        internal void Delete() => RuntimeFile.Delete(FullName);
    }

    internal static class RuntimeDirectory
    {
        internal static bool Exists(string path) => RuntimeFile.Exists(path, true);
        internal static DateTime GetLastWriteTimeUtc(string path) => RuntimeFile.Long(path)
            ? RuntimeFile.Stat(path).Written : Directory.GetLastWriteTimeUtc(path);

        internal static void CreateDirectory(string path)
        {
            if (!RuntimeFile.Long(path)) { Directory.CreateDirectory(path); return; }
            string full = RuntimeFile.FullPath(path);
            string root = Path.GetPathRoot(full);
            string current = root;
            foreach (string part in full.Substring(root.Length).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (Exists(current)) continue;
                if (!CreateDirectoryW(RuntimeFile.Native(current), IntPtr.Zero))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != 183 || !Exists(current)) throw RuntimeFile.Error(current, error);
                }
            }
        }
        internal static void Move(string source, string destination)
        {
            if (!RuntimeFile.Long(source) && !RuntimeFile.Long(destination)) Directory.Move(source, destination);
            else RuntimeFile.Move(source, destination);
        }
        internal static void Delete(string path, bool recursive = false)
        {
            if (!RuntimeFile.Windows || (!recursive && !RuntimeFile.Long(path))) { Directory.Delete(path, recursive); return; }
            // Never recurse through directory junctions or symlinks, including the root.
            string full = RuntimeFile.FullPath(path);
            if (full.TrimEnd('\\').Length <= Path.GetPathRoot(full).TrimEnd('\\').Length)
                throw new IOException("Cannot remove a volume root.");
            if (recursive && (RuntimeFile.GetAttributes(full) & FileAttributes.ReparsePoint) == 0)
                foreach (string item in GetFileSystemEntries(full))
                {
                    if ((RuntimeFile.GetAttributes(item) & FileAttributes.Directory) != 0) Delete(item, true);
                    else RuntimeFile.Delete(item);
                }
            if (!RemoveDirectoryW(RuntimeFile.Native(full))) throw RuntimeFile.Error(full);
        }

        internal static string[] GetFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
            => EnumerateFiles(path, searchPattern, searchOption).ToArray();
        internal static string[] GetDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
            => EnumerateDirectories(path, searchPattern, searchOption).ToArray();
        internal static string[] GetFileSystemEntries(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
            => EnumerateFileSystemEntries(path, searchPattern, searchOption).ToArray();
        internal static IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
            => RuntimeFile.Windows ? Entries(path, searchPattern, false, searchOption) : Directory.EnumerateFiles(path, searchPattern, searchOption);
        internal static IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
            => RuntimeFile.Windows ? Entries(path, searchPattern, true, searchOption) : Directory.EnumerateDirectories(path, searchPattern, searchOption);
        internal static IEnumerable<string> EnumerateFileSystemEntries(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
            => RuntimeFile.Windows ? Entries(path, searchPattern, null, searchOption) : Directory.EnumerateFileSystemEntries(path, searchPattern, searchOption);

        // A short parent can still contain children that Mono cannot enumerate by name.
        private static IEnumerable<string> Entries(string path, string pattern, bool? directory, SearchOption option)
        {
            if (string.IsNullOrEmpty(pattern) || pattern.IndexOfAny(new[] { '\\', '/', ':', '\0' }) >= 0 || pattern == "..")
                throw new ArgumentException("Expected a file name pattern.", nameof(pattern));
            IntPtr search = FindFirstFileW(Path.Combine(RuntimeFile.Native(path), pattern), out FindData item);
            if (search == new IntPtr(-1))
            {
                int code = Marshal.GetLastWin32Error();
                if (code != 2) throw RuntimeFile.Error(path, code);
            }
            else
            {
                try
                {
                    do
                    {
                        if (item.Name == "." || item.Name == "..") continue;
                        if (!directory.HasValue || directory.Value == ((item.Data.Attributes & 16) != 0))
                            yield return Path.Combine(path, item.Name);
                    } while (FindNextFileW(search, out item));
                    int code = Marshal.GetLastWin32Error();
                    if (code != 18) throw RuntimeFile.Error(path, code);
                }
                finally { FindClose(search); }
            }
            if (option == SearchOption.AllDirectories)
                foreach (string child in EnumerateDirectories(path))
                    if ((RuntimeFile.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                        foreach (string entry in Entries(child, pattern, directory, option)) yield return entry;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FindData
        {
            internal RuntimeFile.Metadata Data;
            internal uint Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] internal string AlternateName;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr FindFirstFileW(string pattern, out FindData data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool FindNextFileW(IntPtr search, out FindData data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool FindClose(IntPtr search);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateDirectoryW(string path, IntPtr security);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool RemoveDirectoryW(string path);
    }
}
