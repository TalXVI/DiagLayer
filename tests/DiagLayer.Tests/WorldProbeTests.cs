using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Text;
using DiagLayer;
using HarmonyLib;
using NUnit.Framework;
using UnityEngine;
using static Fakes;

[TestFixture]
public sealed class WorldProbeTests
{
    private static readonly List<(ZRpc Target, string Method, object[] Arguments)> replies = [];
    private static readonly List<ZNetPeer> peers = [];
    private static readonly Transform origin = Fake<Transform>();
    private static readonly Dictionary<Component, ZNetView> views = [];
    private static readonly Action<IntPtr, object> store = Store();
    private static bool isServer = true;
    private static bool isAdmin;
    private static bool allowed;
    private static float now;
    private Harmony fixture = null!;
    private FieldInfo net = null!;
    private FieldInfo objects = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        fixture = new Harmony("DiagLayer.Tests.WorldProbe");
        net = AccessTools.Field(typeof(ZNet), "m_instance");
        objects = AccessTools.Field(typeof(ZDOMan), "s_instance");
        Hook(fixture, typeof(ZNet), "IsServer", IsServer);
        Hook(fixture, typeof(ZNet), "IsAdmin", IsAdmin);
        Hook(fixture, typeof(ZSteamSocket), "GetHostName", HostName);
        Hook(fixture, typeof(ZRpc), "Invoke", Reply, [typeof(string), typeof(object[])]);
        Hook(fixture, typeof(SystemInfo), "get_operatingSystem", Fakes.OperatingSystem);
        Hook(fixture, typeof(Component), "get_transform", Origin);
        Hook(fixture, typeof(Time), "get_realtimeSinceStartup", Now);
        ZNet server = Fake<ZNet>();
        AccessTools.Field(typeof(ZNet), "m_peers").SetValue(server, peers);
        net.SetValue(null, server);
        objects.SetValue(null, FormatterServices.GetUninitializedObject(typeof(ZDOMan)));
        ChestDiagnostics.Configure(Sandbox("probe"), true, 1L << 20);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        ResetDiagnostics();
        fixture.UnpatchSelf();
        net.SetValue(null, null);
        objects.SetValue(null, null);
    }

    [TearDown]
    public void TearDown() => peers.Clear();

    [Test]
    public void ServerAnswersOneReportForPeerPosition()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        Assert.That(
            Ask(7, new Vector3(12, 34, -56)).Contains("position: (12, 34, -56); zone (0, -1)"),
            "position and its 64 m zone"
        );
        Assert.That(!Ask(7).Contains("## World probe"), "no position, no probe");
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity })
        {
            now += 60f;
            Assert.That(Request(7, new Vector3(bad, 0, 0)) == null, "invalid position refused: " + bad);
        }

        Assert.That(Request(Stranger(), 1, null) == null, "unknown connection gets no answer");
    }

    [Test]
    public void ServerThrottlesRequestedReportsPerPeer()
    {
        const string Throttled = "less than 10 seconds ago";
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        string first = Ask(9);
        string repeat = Request(9)!;
        string other = Request(10)!;
        now += 9f;
        string early = Request(9)!;
        now += 1f;
        string later = Request(9)!;
        DiagnosticReport.PeerDisconnecting(Connected(9));
        string reconnected = Request(9)!;

        bool[] throttled = new[] { first, repeat, other, early, later, reconnected }
            .Select(text => text.Contains(Throttled))
            .ToArray();

        // Peer 9 hits throttle on immediate/early retries;
        // another peer, exact cooldown, and reconnect pass
        Assert.That(
            throttled.SequenceEqual([false, true, false, true, false, false]),
            "throttled requests: " + string.Join(", ", throttled)
        );
    }

    [Test]
    public void RefusedPeerGetsNoProbeNowOrLater()
    {
        using (ScopedOverride.ServerAccess(DiagnosticReport.Access.Nobody))
            Assert.That(!Ask(7, Vector3.zero).Contains("## World probe") && !allowed, "refused position answered now");

        using (ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone))
            Assert.That(!Ask(7).Contains("## World probe"), "refused position answered later");
    }

    [Test]
    public void RefusalDoesNotNameTheServersFolder()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Nobody);
        string refusal = Ask(7);
        Assert.That(refusal, Does.Contain("Server report access"));
        Assert.That(refusal, Does.Not.Contain(ChestDiagnostics.Directory));
        Assert.That(refusal, Does.EndWith("to allow this, then restart the server."));
    }

    [Test]
    public void RefusedRequestSavesNothingOnTheServer()
    {
        string reports = Path.Combine(ChestDiagnostics.Directory!, "reports");
        using (ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone))
            Ask(7);

        string[] before = Directory.GetFiles(reports);
        using (ScopedOverride.ServerAccess(DiagnosticReport.Access.Nobody))
            Assert.That(Ask(7), Does.Contain("Server report access"));

        // Only 30 are kept, so every copy saved for a refused player costs the operator a real one
        Assert.That(Directory.GetFiles(reports), Is.EquivalentTo(before));
    }

    [Test]
    public void RepliedReportHidesTheServersFolders()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        string reports = Path.Combine(ChestDiagnostics.Directory!, "reports");
        ChestDiagnostics.RecordText("fixture-path", @"/home/op/server.log; C:\Users\operator\x; from 203.0.113.9");
        string reply = Ask(7);
        Assert.That(reply, Does.Contain("fixture-path"));
        Assert.That(reply, Does.Not.Contain(ChestDiagnostics.Directory!));
        Assert.That(reply, Does.Not.Contain("/home/op/").And.Not.Contain("operator").And.Not.Contain("203.0.113.9"));
        string saved = Directory
            .GetFiles(reports, "*-requested.md")
            .OrderBy(File.GetLastWriteTimeUtc)
            .Select(File.ReadAllText)
            .Last();
        Assert.That(saved, Does.Contain(ChestDiagnostics.Directory!).And.Contain("203.0.113.9"), "operator's copy");
    }

    [Test]
    public void AdminAccessAnswersOnlyConnectedAdmins()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Admins);
        try
        {
            Assert.That(Ask(7).Contains("admins (adminlist.txt)") && !allowed, "ordinary player refused");
            isAdmin = true;
            Assert.That(Ask(7).Contains("# DiagLayer diagnostic report") && allowed, "admin answered");
        }
        finally
        {
            isAdmin = false;
        }
    }

    [Test]
    public void ReportsPartiallyAppliedStoredTerrainEdit()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        using var zone = new EditedZone();
        zone.Level[EditedZone.Centre] = 60;

        // 8m-capped peer clamps the 60m edit down to 8m
        zone.Heights[EditedZone.Centre] = 18;
        string text = Ask(7, Vector3.zero);
        Assert.That(
            text.Contains("generated 10; applied +8; stored +60")
                && text.Contains("LIMITED: this peer stores +60 and applies +8"),
            "limited vertex: " + Lines(text, "heightmap")
        );
        Assert.That(
            text.Contains("owner 123")
                && text.Contains("3 operations; 1 edited vertices, stored from +60 to +60; 1 LIMITED"),
            "zone summary: " + Lines(text, "terrain edits")
        );
        zone.Heights[EditedZone.Centre] = 70;
        text = Ask(7, Vector3.zero);
        Assert.That(
            text.Contains("applied +60; stored +60")
                && text.Contains("applied in full")
                && text.Contains("; 0 LIMITED"),
            "full edit: " + Lines(text, "heightmap")
        );
    }

    [Test]
    public void SmoothingPastTheHeightCapIsNotALimitedEdit()
    {
        using var zone = new EditedZone();

        // Dug or raised as far as the unmodded game allows, then smoothed. Every peer stops at 8 m.
        zone.Heights[EditedZone.Centre] = 18;
        zone.Level[EditedZone.Centre] = 8;
        zone.Smooth[EditedZone.Centre] = 1;
        string text = Capture();
        Assert.That(text, Does.Contain("applied +8; stored +9").And.Contain("; 0 LIMITED"));
        Assert.That(text, Does.Contain("applied up to this peer's height limit").And.Not.Contain("LIMITED: "));
        zone.Level[EditedZone.Centre] = 12;
        text = Capture();
        Assert.That(text, Does.Contain("LIMITED: this peer stores +13 and applies +8"));
    }

    [Test]
    public void NamesModsPatchingTerrainHeightMethods()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        Assert.That(
            Ask(7, Vector3.zero).Contains("terrain hooks: LevelTerrain none; RaiseTerrain none; ApplyToHeightmap none"),
            "unpatched terrain methods"
        );
        var limits = new Harmony("fixture.height.limits");
        try
        {
            var nothing = new HarmonyMethod(AccessTools.Method(typeof(WorldProbeTests), nameof(Nothing)));
            limits.Patch(
                AccessTools.DeclaredMethod(typeof(TerrainComp), "RaiseTerrain"),
                prefix: nothing,
                postfix: nothing,
                transpiler: new HarmonyMethod(AccessTools.Method(typeof(WorldProbeTests), nameof(Same))),
                finalizer: nothing,
                ilmanipulator: null
            );
            Assert.That(
                Ask(7, Vector3.zero)
                    .Contains(
                        "terrain hooks: LevelTerrain none; RaiseTerrain transpiler fixture.height.limits, "
                            + "prefix fixture.height.limits, postfix fixture.height.limits, "
                            + "finalizer fixture.height.limits; ApplyToHeightmap none"
                    ),
                "patched method, hook kinds and owner"
            );
        }
        finally
        {
            limits.UnpatchSelf();
        }
    }

    [Test]
    public void NamesModsPatchingTerrainWithIlManipulators()
    {
        var limits = new Harmony("fixture.il.limits");
        try
        {
            limits.Patch(
                AccessTools.DeclaredMethod(typeof(TerrainComp), "RaiseTerrain"),
                ilmanipulator: new HarmonyMethod(AccessTools.Method(typeof(WorldProbeTests), nameof(Untouched)))
            );
            Assert.That(Capture(), Does.Contain("RaiseTerrain il manipulator fixture.il.limits"));
        }
        finally
        {
            limits.UnpatchSelf();
        }
    }

    [Test]
    public void CreatureListKeepsTheOneLookedAtAndCountsTheRest()
    {
        var all = (List<Character>)AccessTools.Field(typeof(Character), "s_characters").GetValue(null);
        Character[] before = all.ToArray();
        var hook = new Harmony("DiagLayer.Tests.WorldProbe.Creatures");
        Hook(hook, typeof(WorldProbe), "CreatureLine", CreatureRow);
        try
        {
            all.Clear();
            for (int i = 0; i < 30; i++)
                all.Add(Creature(new ZDOID(5, (uint)i + 1)));

            string text = string.Join("\n", WorldProbe.Capture(Vector3.zero, new ZDOID(5, 30)));
            Assert.That(text.Split('\n').Count(line => line.Contains("creature-row")), Is.EqualTo(26));
            Assert.That(text, Does.Contain("creature-row 5:30 True").And.Contain("(4 farther creatures not listed)"));

            // Nobody looked at anything, so a creature without an ID isn't a match either
            all.Add(Creature(ZDOID.None));
            text = Capture();
            Assert.That(text.Split('\n').Count(line => line.Contains("creature-row")), Is.EqualTo(25));
            Assert.That(text, Does.Contain("(6 farther creatures not listed)"));
        }
        finally
        {
            hook.UnpatchSelf();
            all.Clear();
            all.AddRange(before);
        }
    }

    [Test]
    public void SyncedPrefabListSaysWhatItLeavesOut()
    {
        List<IMonoUpdater> instances = ZSyncTransform.Instances;
        IMonoUpdater[] before = instances.ToArray();
        var hook = new Harmony("DiagLayer.Tests.WorldProbe.Prefabs");
        Hook(hook, typeof(WorldProbe), "Tally", TallyOne);
        try
        {
            instances.Clear();
            for (int i = 0; i < 18; i++)
                instances.Add(Fake<ZSyncTransform>());

            string text = Capture();
            Assert.That(text.Split('\n').Count(line => line.StartsWith("synced prefab ")), Is.EqualTo(15));
            Assert.That(text, Does.Contain("(3 more prefabs not listed)"));
            // Nothing measured idle sync in this run, so 0 would be made up
            Assert.That(text, Does.Contain("; settled n/a").And.Not.Contain("; settled 0"));
        }
        finally
        {
            hook.UnpatchSelf();
            instances.Clear();
            instances.AddRange(before);
        }
    }

    [Test]
    public void EmptyWorldStillReportsEverySection()
    {
        // Base areas need Unity physics, which the offline host doesn't have
        string[] lines = WorldProbe
            .Capture(Vector3.zero, ZDOID.None)
            .Where(line => !line.StartsWith("base protection", StringComparison.Ordinal))
            .ToArray();

        Assert.That(
            lines,
            Is.EqualTo(
                new[]
                {
                    "position: (0, 0, 0); zone (0, 0); water level unknown",
                    "ground: no terrain collider here. This peer has not loaded the zone.",
                    "heightmap: none loaded here",
                    "terrain hooks: LevelTerrain none; RaiseTerrain none; ApplyToHeightmap none",
                    "height limit mod: digitalroot.mods.heightmapunlimitedjvl absent",
                    "spawn system: none loaded for this zone (0 loaded on this peer)",
                    "workbench mod: Azumatt.AzuWorkbenchTweaks absent",
                    "creatures within 64 m: 0",
                    "synced objects: none loaded",
                }
            )
        );
    }

    [Test]
    public void SyncedObjectsAreCountedByOwner()
    {
        const long Self = 100;
        const long Server = 200;
        const long Other = 300;
        var world = new Harmony("DiagLayer.Tests.WorldProbe.Synced");
        FieldInfo session = AccessTools.Field(typeof(ZDOMan), "m_sessionID");
        FieldInfo status = AccessTools.Field(typeof(ZNet), "m_connectionStatus");
        object previousStatus = status.GetValue(null);
        try
        {
            Hook(world, typeof(Component), "GetComponentFastPath", ViewOf);
            Hook(world, typeof(Component), "get_gameObject", AnyObject);
            Hook(world, typeof(UnityEngine.Object), "get_name", CloneName);
            isServer = false;
            peers.Add(Peer(Server, ""));
            session.SetValue(ZDOMan.instance, Self);
            status.SetValue(null, ZNet.ConnectionStatus.Connected);

            foreach (long owner in new[] { Self, Server, Server, Other, Other, Other, 0, 0, 0, 0 })
            {
                ZSyncTransform sync = Fake<ZSyncTransform>();
                ZNetView view = Fake<ZNetView>();
                var record = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO));
                record.m_uid = new ZDOID(1, NextId());
                record.SetOwnerInternal(owner);
                AccessTools.Field(typeof(ZNetView), "m_zdo").SetValue(view, record);
                views[sync] = view;
                ZSyncTransform.Instances.Add(sync);
            }

            string[] lines = WorldProbe.Capture(Vector3.zero, ZDOID.None);
            string synced = string.Join(
                " | ",
                lines.Where(line => line.StartsWith("synced", StringComparison.Ordinal))
            );
            Assert.That(
                synced.Contains("synced objects: 10 loaded; owner self 1, server 2, other 3, none 4;")
                    && synced.Contains("synced prefab Boar: 10; owner self/server/other/none 1/2/3/4;"),
                synced
            );
        }
        finally
        {
            ZSyncTransform.Instances.Clear();
            views.Clear();
            status.SetValue(null, previousStatus);
            session.SetValue(ZDOMan.instance, 0L);
            peers.Clear();
            isServer = true;
            world.UnpatchSelf();
        }
    }

    // One loaded 64 m zone, flat at 10 m, with room for stored edits
    private sealed class EditedZone : IDisposable
    {
        private const int Side = 65;
        internal const int Centre = 32 * Side + 32;
        internal readonly List<float> Heights = Enumerable.Repeat(10f, Side * Side).ToList();
        internal readonly float[] Level = new float[Side * Side];
        internal readonly float[] Smooth = new float[Side * Side];
        private readonly List<Heightmap> maps =
            (List<Heightmap>)AccessTools.Field(typeof(Heightmap), "s_heightmaps").GetValue(null);
        private readonly List<TerrainComp> compilers =
            (List<TerrainComp>)AccessTools.Field(typeof(TerrainComp), "s_instances").GetValue(null);
        private readonly Heightmap map = Fake<Heightmap>();
        private readonly TerrainComp edits = Fake<TerrainComp>();

        internal EditedZone()
        {
            map.m_width = 64;
            map.m_scale = 1;
            AccessTools.Field(typeof(Heightmap), "m_heights").SetValue(map, Heights);

            AccessTools
                .Field(typeof(Heightmap), "m_buildData")
                .SetValue(
                    map,
                    new HeightmapBuilder.HMBuildData(Vector3.zero, 64, 1, false, null!)
                    {
                        m_baseHeights = Enumerable.Repeat(10f, Side * Side).ToList(),
                    }
                );

            ZNetView view = Fake<ZNetView>();
            var record = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO));
            record.m_uid = new ZDOID(1, NextId());
            record.SetOwnerInternal(123);
            AccessTools.Field(typeof(ZNetView), "m_zdo").SetValue(view, record);

            foreach (
                (string field, object value) in new (string, object)[]
                {
                    ("m_size", 64f),
                    ("m_operations", 3),
                    ("m_levelDelta", Level),
                    ("m_smoothDelta", Smooth),
                    ("m_nview", view),
                }
            )
            {
                AccessTools.Field(typeof(TerrainComp), field).SetValue(edits, value);
            }

            maps.Add(map);
            compilers.Add(edits);
        }

        public void Dispose()
        {
            maps.Remove(map);
            compilers.Remove(edits);
        }
    }

    private static string Capture() => string.Join("\n", WorldProbe.Capture(Vector3.zero, ZDOID.None));

    private static string Ask(long sender, Vector3? point = null)
    {
        now += 60f;
        return Request(sender, point)!;
    }

    private static string? Request(long sender, Vector3? point = null) =>
        Request(Connected(sender).m_rpc, sender * 1000, point);

    // Null when the server says nothing at all
    private static string? Request(ZRpc from, long request, Vector3? point)
    {
        var packet = new ZPackage();
        packet.Write(request);
        packet.Write(point.HasValue);
        if (point.HasValue)
        {
            packet.Write(point.Value);
            packet.Write(ZDOID.None);
        }

        replies.Clear();
        Call(typeof(DiagnosticReport), "ReceiveRequest", from, new ZPackage(packet.GetArray()));
        if (replies.Count == 0)
            return null;

        (ZRpc target, string method, object[] arguments) = replies.Single();
        Assert.That(target == from && method == "DiagLayer.ReportReply.v2", "reply went back to its asker: " + method);
        var reply = new ZPackage(((ZPackage)arguments[0]).GetArray());
        Assert.That(reply.ReadLong() == request, "reply names its request");
        allowed = reply.ReadBool();
        return Encoding.UTF8.GetString(reply.ReadByteArray());
    }

    private static ZNetPeer Connected(long uid)
    {
        ZNetPeer? peer = peers.Find(value => value.m_uid == uid);
        if (peer == null)
        {
            peer = Peer(uid, "peer " + uid);
            peers.Add(peer);
        }

        return peer;
    }

    private static ZRpc Stranger() => (ZRpc)FormatterServices.GetUninitializedObject(typeof(ZRpc));

    private static Character Creature(ZDOID uid)
    {
        Character creature = Fake<Character>();
        ZNetView view = Fake<ZNetView>();
        if (!uid.IsNone())
        {
            var record = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO));
            record.m_uid = uid;
            AccessTools.Field(typeof(ZNetView), "m_zdo").SetValue(view, record);
        }

        AccessTools.Field(typeof(Character), "m_nview").SetValue(creature, view);
        return creature;
    }

    private static void Untouched(MethodBase _) { }

    private static bool CreatureRow(Character __0, bool __2, ref string __result)
    {
        __result = "creature-row " + __0.GetZDOID() + " " + __2;
        return false;
    }

    // Tally reads half of Unity off the object, give every fake its own prefab name instead
    private static bool TallyOne(IMonoUpdater __0, object __1, IDictionary __2)
    {
        object counts = Activator.CreateInstance(__1.GetType(), true);
        foreach (object target in new[] { __1, counts })
        {
            FieldInfo count = AccessTools.Field(target.GetType(), "Count");
            count.SetValue(target, (int)count.GetValue(target) + 1);
        }

        __2.Add("prefab " + __2.Count, counts);
        return false;
    }

    // GetComponent<T> hands Unity a raw pointer to write the result to, and C# won't write an object through one
    private static Action<IntPtr, object> Store()
    {
        var method = new DynamicMethod("Store", null, [typeof(IntPtr), typeof(object)], typeof(WorldProbeTests), true);
        ILGenerator code = method.GetILGenerator();
        code.Emit(OpCodes.Ldarg_0);
        code.Emit(OpCodes.Ldarg_1);
        code.Emit(OpCodes.Stind_Ref);
        code.Emit(OpCodes.Ret);
        return (Action<IntPtr, object>)method.CreateDelegate(typeof(Action<IntPtr, object>));
    }

    private static bool ViewOf(Component __instance, Type __0, IntPtr __1)
    {
        if (__0 == typeof(ZNetView))
            store(__1 - IntPtr.Size, views[__instance]);

        return false;
    }

    private static bool AnyObject(ref GameObject __result)
    {
        __result = Fake<GameObject>();
        return false;
    }

    private static bool CloneName(ref string __result)
    {
        __result = "Boar(Clone)";
        return false;
    }

    private static string Lines(string text, string start) =>
        string.Join(" | ", text.Split('\n').Where(line => line.StartsWith(start, StringComparison.Ordinal)));

    private static IEnumerable<CodeInstruction> Same(IEnumerable<CodeInstruction> code) => code;

    private static void Nothing() { }

    private static bool IsServer(ref bool __result)
    {
        __result = isServer;
        return false;
    }

    private static bool IsAdmin(string __0, ref bool __result)
    {
        __result = isAdmin && __0 == "76561198000000001";
        return false;
    }

    private static bool HostName(ref string __result)
    {
        __result = "76561198000000001";
        return false;
    }

    private static bool Reply(ZRpc __instance, string __0, object[] __1)
    {
        replies.Add((__instance, __0, __1));
        return false;
    }

    private static bool Now(ref float __result)
    {
        __result = now;
        return false;
    }

    private static bool Origin(ref Transform __result)
    {
        __result = origin;
        return false;
    }
}
