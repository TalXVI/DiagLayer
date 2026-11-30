using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using HarmonyLib;

namespace DiagLayer
{
    // Tracks loaded chests for diagnostics. ZNetScene wipes m_zdo before destroying
    // the view, so key lifetime off ZNetView and stash the ZDOID in Awake.
    internal static class ContainerTracker
    {
        private static readonly AccessTools.FieldRef<Container, ZNetView> view = AccessTools.FieldRefAccess<
            Container,
            ZNetView
        >(AccessTools.Field(typeof(Container), "m_nview"));

        private static readonly AccessTools.FieldRef<Container, uint> lastRevision = AccessTools.FieldRefAccess<
            Container,
            uint
        >(AccessTools.Field(typeof(Container), "m_lastRevision"));

        private static readonly Dictionary<ZNetView, Container> views = new Dictionary<ZNetView, Container>(
            ReferenceComparer<ZNetView>.Instance
        );

        private static readonly Dictionary<Container, ZDOID> ids = new Dictionary<Container, ZDOID>(
            ReferenceComparer<Container>.Instance
        );

        private static readonly Dictionary<ZDOID, Container> containers = [];
        private static readonly Dictionary<Inventory, Container> inventories = [];
        private static readonly Dictionary<ZDOID, (uint Revision, string Hash)> hashes = [];

        internal static ZNetView? View(Container? chest)
        {
            ZNetView? owner = chest == null ? null : view(chest);
            return owner == null ? null : owner;
        }

        // Returns null as soon as ZNetScene resets the view, even before Unity destroys the GO
        internal static ZDO? LiveZdo(Container? chest)
        {
            ZNetView? live = View(chest);
            return live != null ? live.GetZDO() : null;
        }

        internal static ZDOID? IdOf(Container? chest) =>
            !ReferenceEquals(chest, null) && ids.TryGetValue(chest, out ZDOID id) ? id : LiveZdo(chest)?.m_uid;

        internal static uint LoadedRevision(Container chest) => lastRevision(chest);

        internal static Container? Find(ZDOID id) =>
            containers.TryGetValue(id, out Container chest) && LiveZdo(chest) != null ? chest : null;

        internal static Container? Find(Inventory inventory) =>
            inventories.TryGetValue(inventory, out Container chest) && LiveZdo(chest) != null ? chest : null;

        internal static int Count => containers.Count;

        internal static string PayloadHash(ZDO zdo)
        {
            if (
                hashes.TryGetValue(zdo.m_uid, out (uint Revision, string Hash) cached)
                && cached.Revision == zdo.DataRevision
            )
                return cached.Hash;

            byte[]? payload = zdo.GetByteArray(ZDOVars.s_items);
            string hash = "";
            if (payload != null)
            {
                using (var sha = SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", "").ToLowerInvariant();
            }

            if (hashes.Count > 4096)
                hashes.Clear();

            hashes[zdo.m_uid] = (zdo.DataRevision, hash);
            return hash;
        }

        internal static void Track(Container __instance)
        {
            try
            {
                ZNetView? nview = View(__instance);
                if (nview == null || !nview.IsValid() || __instance.GetInventory() == null || views.ContainsKey(nview))
                    return;

                ZDOID id = nview.GetZDO().m_uid;
                views[nview] = __instance;
                ids[__instance] = id;
                containers[id] = __instance;
                inventories[__instance.GetInventory()] = __instance;
                ChestDiagnostics.Record("container-loaded", __instance);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ContainerTracker.Track", error);
            }
        }

        internal static void Forget(ZNetView __instance)
        {
            try
            {
                if (!views.TryGetValue(__instance, out Container chest))
                    return;

                ZDOID id = ids[chest];
                ChestDiagnostics.Record("container-unloaded", chest);
                views.Remove(__instance);
                ids.Remove(chest);
                inventories.Remove(chest.GetInventory());
                hashes.Remove(id);

                if (containers.TryGetValue(id, out Container current) && ReferenceEquals(current, chest))
                    containers.Remove(id);

                DiagnosticsPatch.Forget(id);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ContainerTracker.Forget", error);
            }
        }

        internal static void Reset()
        {
            views.Clear();
            ids.Clear();
            containers.Clear();
            inventories.Clear();
            hashes.Clear();
            DiagnosticsPatch.ClearState();
        }
    }
}
