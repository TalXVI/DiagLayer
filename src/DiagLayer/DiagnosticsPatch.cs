using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace DiagLayer
{
    // Read-only hooks for diagnostics logging, none of these should touch gameplay
    internal static class DiagnosticsPatch
    {
        private const string Owner = "DiagLayer.Diagnostics";
        private static readonly Harmony harmony = new Harmony(Owner);
        private static readonly List<(MethodBase Target, MethodInfo Hook)> hooks = [];
        private static readonly HashSet<MethodBase> targets = [];
        private static readonly HashSet<MethodBase> built = [];
        private static readonly MethodInfo builtMarker = AccessTools.DeclaredMethod(
            typeof(DiagnosticsPatch),
            nameof(Built)
        );
        private static readonly Dictionary<ZDOID, SyncState> states = [];

        private readonly record struct SyncState(long Owner, uint Data, uint Loaded, bool Use, int Replicated);

        private static readonly Dictionary<ZDOID, string> contents = [];

        // Inventory.Load fires Inventory.Changed, track it so we don't double-log
        [ThreadStatic]
        private static Container? loading;

        private static bool installed;
        private static bool verified;
        internal static bool Enabled { get; private set; }

        internal static void Install()
        {
            if (installed)
                return;

            if (!ChestDiagnostics.Enabled)
                return;

            try
            {
                Postfix(Method(typeof(Container), "Awake", typeof(void)), nameof(TrackContainer), Priority.Last);
                Prefix(Method(typeof(ZNetView), "OnDestroy", typeof(void)), nameof(ForgetView));
                Postfix(Method(typeof(ZNet), "Shutdown", typeof(void), typeof(bool)), nameof(ResetContainers));

                Prefix(Method(typeof(Container), "SetInUse", typeof(void), typeof(bool)), nameof(Use), Priority.Last);
                Prefix(Method(typeof(Container), "CheckForChanges", typeof(void)), nameof(Check));
                MethodInfo load = Method(typeof(Container), "Load", typeof(bool));
                Prefix(load, nameof(Loading));
                Postfix(load, nameof(Loaded));
                Finalizer(load, nameof(LoadEnded));
                MethodInfo save = Method(typeof(Container), "Save", typeof(void));
                Prefix(save, nameof(Saving));
                Postfix(save, nameof(Saved));
                Postfix(
                    Method(typeof(Inventory), "Changed", typeof(void), typeof(bool), typeof(bool)),
                    nameof(InventoryChanged)
                );
                Prefix(Method(typeof(ZDO), "SetOwner", typeof(void), typeof(long)), nameof(OwnerChanging));
                Prefix(
                    Method(typeof(ZDOMan), "RPC_ZDOData", typeof(void), typeof(ZRpc), typeof(ZPackage)),
                    nameof(Received)
                );
                Postfix(Method(typeof(Game), "Start", typeof(void)), nameof(GameStarted));
                Postfix(Method(typeof(Player), "OnSpawned", typeof(void), typeof(bool)), nameof(Spawned));
                Prefix(Method(typeof(ZNet), "Disconnect", typeof(void), typeof(ZNetPeer)), nameof(Disconnecting));
                Prefix(Method(typeof(ZNet), "Shutdown", typeof(void), typeof(bool)), nameof(ShuttingDown));
                Postfix(Method(typeof(ZRoutedRpc), "AddPeer", typeof(void), typeof(ZNetPeer)), nameof(PeerAdded));
                installed = true;
            }
            catch (Exception error)
            {
                Rollback("install failed: " + error);
            }
        }

        internal static void Verify()
        {
            if (verified || !installed)
                return;

            foreach ((MethodBase target, MethodInfo hook) in hooks)
            {
                Patches? info = Harmony.GetPatchInfo(target);
                int count =
                    info == null
                        ? 0
                        : info
                            .Prefixes.Concat(info.Postfixes)
                            .Concat(info.Finalizers)
                            .Concat(info.ILManipulators)
                            .Count(patch => patch.owner == Owner && patch.PatchMethod == hook);

                if (count != 1)
                {
                    Rollback($"expected one {Owner} hook {hook.Name} on {target.DeclaringType?.Name}.{target.Name}.");
                    return;
                }
            }

            foreach (MethodBase target in targets)
            {
                if (!built.Contains(target))
                {
                    Rollback($"target {target.DeclaringType?.Name}.{target.Name} was not rebuilt after patching.");
                    return;
                }
            }

            verified = true;
            Enabled = true;
            DiagLog.Info(
                "DiagLayer: APPLIED; chest, crafting, network and error events are recorded, and /dl_mark and "
                    + "/dl_report can send reports to a server that collects them."
            );
        }

        private static void Rollback(string reason)
        {
            harmony.UnpatchSelf();
            hooks.Clear();
            targets.Clear();
            built.Clear();
            installed = false;
            verified = false;
            Enabled = false;
            DiagLog.Error("DiagLayer: NOT APPLIED; " + reason);
        }

        private static MethodInfo Method(Type type, string name, Type returnType, params Type[] parameters)
        {
            MethodInfo? method = type.GetMethod(
                name,
                BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                parameters,
                null
            );

            if (
                method == null
                || method.ReturnType != returnType
                || !method.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters)
            )
            {
                throw new MissingMethodException(type.FullName, name);
            }

            return method;
        }

        private static void Built(MethodBase original) => built.Add(original);

        private static HarmonyMethod? TrackTarget(MethodInfo target)
        {
            built.Remove(target);
            if (!targets.Add(target))
                return null;

            hooks.Add((target, builtMarker));
            return new HarmonyMethod(builtMarker);
        }

        private static void Prefix(MethodInfo target, string hookName, int priority = Priority.Normal)
        {
            MethodInfo hook = AccessTools.DeclaredMethod(typeof(DiagnosticsPatch), hookName);
            HarmonyMethod? manipulator = TrackTarget(target);
            hooks.Add((target, hook));
            harmony.Patch(target, prefix: new HarmonyMethod(hook) { priority = priority }, ilmanipulator: manipulator);
        }

        private static void Postfix(MethodInfo target, string hookName, int priority = Priority.Normal)
        {
            MethodInfo hook = AccessTools.DeclaredMethod(typeof(DiagnosticsPatch), hookName);
            HarmonyMethod? manipulator = TrackTarget(target);
            hooks.Add((target, hook));
            harmony.Patch(target, postfix: new HarmonyMethod(hook) { priority = priority }, ilmanipulator: manipulator);
        }

        private static void Finalizer(MethodInfo target, string hookName)
        {
            MethodInfo hook = AccessTools.DeclaredMethod(typeof(DiagnosticsPatch), hookName);
            HarmonyMethod? manipulator = TrackTarget(target);
            hooks.Add((target, hook));
            harmony.Patch(target, finalizer: new HarmonyMethod(hook), ilmanipulator: manipulator);
        }

        private static void TrackContainer(Container __instance) => ContainerTracker.Track(__instance);

        private static void ForgetView(ZNetView __instance) => ContainerTracker.Forget(__instance);

        private static void ResetContainers() => ContainerTracker.Reset();

        // MUC spams SetInUse(true) EVERY SINGLE FRAME while a chest is open. Only log when it actually changes.
        private static void Use(Container __instance, bool __0)
        {
            try
            {
                if (__0 && __instance.IsInUse())
                    return;

                if (ContainerTracker.LiveZdo(__instance) != null)
                    ChestDiagnostics.Record(__0 ? "open-use" : "close-use", __instance);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("SetInUse", error);
            }
        }

        // Also gets spammed every frame by MUC, keep the fast path cheap
        private static void Check(Container __instance)
        {
            try
            {
                ZDO? zdo = ContainerTracker.LiveZdo(__instance);
                if (zdo == null)
                    return;

                var state = new SyncState(
                    zdo.GetOwner(),
                    zdo.DataRevision,
                    ContainerTracker.LoadedRevision(__instance),
                    __instance.IsInUse(),
                    zdo.GetInt(ZDOVars.s_inUse)
                );

                if (states.TryGetValue(zdo.m_uid, out SyncState previous) && previous == state)
                    return;

                bool first = !states.ContainsKey(zdo.m_uid);
                states[zdo.m_uid] = state;

                if (!first)
                    ChestDiagnostics.Record("state-change", __instance, Describe(previous, state));
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("Check", error);
            }
        }

        private static string Describe(SyncState before, SyncState after)
        {
            var changes = new List<string>();

            if (before.Owner != after.Owner)
                changes.Add("owner " + before.Owner + "->" + after.Owner);

            if (before.Data != after.Data)
                changes.Add("data_revision " + before.Data + "->" + after.Data);

            if (before.Loaded != after.Loaded)
                changes.Add("loaded_revision " + before.Loaded + "->" + after.Loaded);

            if (before.Use != after.Use)
                changes.Add("local_use " + before.Use + "->" + after.Use);

            if (before.Replicated != after.Replicated)
                changes.Add("replicated_use " + before.Replicated + "->" + after.Replicated);

            return string.Join(";", changes);
        }

        private static void Contents(Container chest, string kind)
        {
            ZDOID? id = ContainerTracker.IdOf(chest);
            if (id == null || ContainerTracker.LiveZdo(chest) == null)
                return;

            string items = ChestDiagnostics.Items(chest.GetInventory());
            if (contents.TryGetValue(id.Value, out string previous) && previous == items)
                return;

            contents[id.Value] = items;
            ChestDiagnostics.RecordContents(kind, chest, items);
        }

        private static void Loading(Container __instance, out Container? __state)
        {
            __state = loading;
            loading = __instance;
        }

        // Don't throw from a finalizer or it swallows the real exception
        private static Exception? LoadEnded(Exception? __exception, Container? __state)
        {
            loading = __state;
            return __exception;
        }

        private static void Loaded(Container __instance, bool __result)
        {
            if (!__result)
                return;

            try
            {
                Contents(__instance, "inventory-refreshed");
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("Load", error);
            }
        }

        private static void Saving(Container __instance)
        {
            try
            {
                ZNetView? nview = ContainerTracker.View(__instance);
                if (nview == null || !nview.IsValid() || nview.IsOwner())
                    return;

                // Valheim blindly takes whatever has the higher revision and doesn't even care who owns the ZDO,
                // so a stale non-owner save just overwrites the whole fucking chest
                // with whatever it had when it last saved
                ChestDiagnostics.Record(
                    "NON_OWNER_WRITE",
                    __instance,
                    "a peer saved a chest it does not own",
                    Severity.Problem,
                    "stack: " + ChestDiagnostics.Stack(1, 14)
                );
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("Saving", error);
            }
        }

        private static void Saved(Container __instance)
        {
            try
            {
                Contents(__instance, "inventory-saved");
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("Save", error);
            }
        }

        private static void InventoryChanged(Inventory __instance)
        {
            try
            {
                ItemLedger.InventoryChanged(__instance);
                Container? chest = ContainerTracker.Find(__instance);
                if (!ReferenceEquals(chest, null) && !ReferenceEquals(chest, loading))
                    Contents(chest, "inventory-changed");
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("Inventory.Changed", error);
            }
        }

        private static void OwnerChanging(ZDO __instance, long __0)
        {
            try
            {
                Container? chest = ContainerTracker.Find(__instance.m_uid);
                if (!ReferenceEquals(chest, null) && __instance.GetOwner() != __0)
                {
                    ChestDiagnostics.Record(
                        "owner-assignment",
                        chest,
                        "from=" + __instance.GetOwner() + ";to=" + __0,
                        Severity.Info,
                        "stack: " + ChestDiagnostics.Stack(1, 10)
                    );
                }
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("SetOwner", error);
            }
        }

        // Peek at the packet and put its cursor back. NEVER let this throw!
        // ZRpc drops the whole packet on an exception,
        // and EndOfStreamException makes it kick the peer for a "version mismatch"
        // Thanks IronGate!! Very cool!!! :)
        private static void Received(ZRpc __0, ZPackage __1)
        {
            if (ContainerTracker.Count == 0)
                return;

            int start = __1.GetPos();
            try
            {
                int invalidated = __1.ReadInt();
                for (int i = 0; i < invalidated; i++)
                    __1.ReadZDOID();

                while (true)
                {
                    ZDOID id = __1.ReadZDOID();
                    if (id.IsNone())
                        break;

                    ushort ownerRevision = __1.ReadUShort();
                    uint revision = __1.ReadUInt();
                    long owner = __1.ReadLong();
                    Vector3 position = __1.ReadVector3();
                    int size = __1.ReadInt();
                    __1.SetPos(__1.GetPos() + size);
                    Container? chest = ContainerTracker.Find(id);
                    ZDO? zdo = ContainerTracker.LiveZdo(chest);
                    // Moving boats and carts bump DataRevision constantly for position sync,
                    // ignore those unless the owner changed
                    if (
                        !ReferenceEquals(chest, null)
                        && zdo != null
                        && (owner != zdo.GetOwner() || (revision != zdo.DataRevision && position == zdo.GetPosition()))
                    )
                    {
                        ChestDiagnostics.Record(
                            "network-arrival",
                            chest,
                            "from_peer="
                                + PeerOf(__0)
                                + ";incoming_owner="
                                + owner
                                + ";incoming_owner_revision="
                                + ownerRevision
                                + ";local_owner_revision="
                                + zdo.OwnerRevision
                                + ";incoming_data_revision="
                                + revision
                                + ";applies_data="
                                + (revision > zdo.DataRevision)
                        );
                    }
                }
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("RPC_ZDOData", error);
            }
            finally
            {
                __1.SetPos(start);
            }
        }

        private static string PeerOf(ZRpc? rpc)
        {
            if (rpc == null || ZNet.instance == null)
                return "";

            ZNetPeer? peer = ZNet.instance.GetPeers().Find(value => value.m_rpc == rpc);
            if (peer == null)
                return "";

            return peer.m_uid + (peer.m_server ? "(server)" : "");
        }

        private static void GameStarted()
        {
            try
            {
                DiagnosticReport.GameStarted();
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("GameStarted", error);
            }
        }

        private static void Spawned(Player __instance)
        {
            try
            {
                if (__instance == Player.m_localPlayer)
                    DiagnosticReport.LocalPlayerSpawned(__instance);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("Spawned", error);
            }
        }

        private static void Disconnecting(ZNetPeer __0)
        {
            try
            {
                DiagnosticReport.PeerDisconnecting(__0);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("Disconnecting", error);
            }
        }

        // Don't let this throw or ZNet.Shutdown aborts before saving the world
        private static void ShuttingDown()
        {
            try
            {
                DiagnosticReport.WorldShutdown();
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ShuttingDown", error);
            }
        }

        private static void PeerAdded(ZNetPeer __0) => ReportUpload.PeerAdded(__0);

        internal static void Forget(ZDOID id)
        {
            states.Remove(id);
            contents.Remove(id);
        }

        internal static void ClearState()
        {
            states.Clear();
            contents.Clear();
        }

        internal static void Reset()
        {
            harmony.UnpatchSelf();
            hooks.Clear();
            targets.Clear();
            built.Clear();
            ClearState();
            installed = false;
            verified = false;
            Enabled = false;
        }
    }
}
