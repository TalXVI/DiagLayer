using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using UnityEngine;

namespace DiagLayer
{
    internal static class DiagLog
    {
        internal static Action<string> Info = _ => { };
        internal static Action<string> Warning = _ => { };
        internal static Action<string> Error = _ => { };

        private static readonly object hashGate = new object();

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

            lock (hashGate)
            {
                if (
                    hashes.TryGetValue(path, out (long Length, DateTime Written, string Hash) known)
                    && known.Length == length
                    && known.Written == written
                )
                {
                    return known.Hash;
                }
            }

            string hash;
            using (var sha = SHA256.Create())
            using (FileStream file = File.OpenRead(path))
                hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");

            lock (hashGate)
                hashes[path] = (length, written, hash);

            return hash;
        }
    }

    internal static class KnownMods
    {
        internal const string CrossModCompat = "CrossModCompat";
        internal const string DeepNorthCompat = "DeepNorthCompat";
        internal const string MultiUserChest = "com.maxsch.valheim.MultiUserChest";
        internal const string QuickStack = "goldenrevolver.quick_stack_store";
        internal const string CraftyBoxes = "Azumatt.AzuCraftyBoxes";
        internal const string AaaCrafting = "Azumatt.AzuAntiArthriticCrafting";
        internal const string ReforgedPotential = "akuichi.ReforgedPotential";
        internal const string ImpactfulSkills = "MidnightsFX.ImpactfulSkills";
        internal const string Vpo = "dev.ontrigger.vpo";
        internal const string Vcp = "MidnightsFX.ValheimCommunityPatch";
        internal const string ValheimTune = "akoozie.valheimtune";
        internal const string BetterMap = "xtav1m.BetterMap";
        internal const string Cartography = "advize.CartographySkill";
        internal const string TeleportEverything = "odinplus.TeleportEverything";
        internal const string SteadyFrame = "ru.ivest.steadyframe";
        internal const string FarLands = "ru.ivest.farlands";
        internal const string HeightmapUnlimited = "digitalroot.mods.heightmapunlimitedjvl";
        internal const string WorkbenchTweaks = "Azumatt.AzuWorkbenchTweaks";
    }

    // Compare by actual reference.
    // Unity's cursed == override fakes destroyed objects as null and destroys dictionary keys.
    internal sealed class ReferenceComparer<T> : IEqualityComparer<T>
        where T : class
    {
        internal static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();

        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
