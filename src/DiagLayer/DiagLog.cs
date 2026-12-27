using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using UnityEngine;

namespace DiagLayer
{
    internal static class DiagLog
    {
        internal static Action<string> Info = _ => { };
        internal static Action<string> Warning = _ => { };
        internal static Action<string> Error = _ => { };

        private static readonly Dictionary<string, (long Length, DateTime Written, string Hash)> hashes =
            new Dictionary<string, (long, DateTime, string)>(StringComparer.Ordinal);

        internal static bool IsServer() =>
            Application.platform
                is RuntimePlatform.WindowsServer
                    or RuntimePlatform.LinuxServer
                    or RuntimePlatform.OSXServer;

        internal static string Sha256(string path)
        {
            var info = new FileInfo(path);
            long length = info.Length;
            DateTime written = info.LastWriteTimeUtc;

            if (
                hashes.TryGetValue(path, out (long Length, DateTime Written, string Hash) known)
                && known.Length == length
                && known.Written == written
            )
            {
                return known.Hash;
            }

            string hash;
            using (var sha = SHA256.Create())
            using (FileStream file = File.OpenRead(path))
                hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");

            hashes[path] = (length, written, hash);
            return hash;
        }
    }

    internal static class KnownMods
    {
        internal const string CrossModCompat = "CrossModCompat";
        internal const string DeepNorthCompat = "DeepNorthCompat";
    }
}
