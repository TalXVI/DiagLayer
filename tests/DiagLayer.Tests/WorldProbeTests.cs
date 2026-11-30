using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using DiagLayer;
using HarmonyLib;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class WorldProbeTests
{
    private static readonly List<object[]> replies = [];
    private static readonly Transform origin = Fake<Transform>();
    private static uint id = 90000;
    private static float now;
    private Harmony fixture = null!;
    private FieldInfo net = null!;
    private FieldInfo routed = null!;
    private FieldInfo objects = null!;
    private object? previousNet;
    private object? previousRouted;
    private object? previousObjects;
    private List<Heightmap> maps = null!;
    private List<TerrainComp> compilers = null!;
    private Heightmap map = null!;
    private TerrainComp edits = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        fixture = new Harmony("DiagLayer.Tests.WorldProbe");
        net = AccessTools.Field(typeof(ZNet), "m_instance");
        routed = AccessTools.Field(typeof(ZRoutedRpc), "s_instance");
        objects = AccessTools.Field(typeof(ZDOMan), "s_instance");
        previousNet = net.GetValue(null);
        previousRouted = routed.GetValue(null);
        previousObjects = objects.GetValue(null);
        maps = (List<Heightmap>)AccessTools.Field(typeof(Heightmap), "s_heightmaps").GetValue(null);
        compilers = (List<TerrainComp>)AccessTools.Field(typeof(TerrainComp), "s_instances").GetValue(null);
        map = Fake<Heightmap>();
        edits = Fake<TerrainComp>();

        string directory = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "sandbox",
            "probe-" + Guid.NewGuid().ToString("N")
        );

        Hook(fixture, typeof(ZNet), "IsServer", nameof(True));
        Hook(
            fixture,
            typeof(ZRoutedRpc),
            "InvokeRoutedRPC",
            nameof(Reply),
            [typeof(long), typeof(string), typeof(object[])]
        );
        Hook(fixture, typeof(SystemInfo), "get_operatingSystem", nameof(OperatingSystem));
        Hook(fixture, typeof(Component), "get_transform", nameof(Origin));
        Hook(fixture, typeof(Time), "get_realtimeSinceStartup", nameof(Now));
        ZNet server = Fake<ZNet>();
        AccessTools.Field(typeof(ZNet), "m_peers").SetValue(server, new List<ZNetPeer>());
        net.SetValue(null, server);
        routed.SetValue(null, FormatterServices.GetUninitializedObject(typeof(ZRoutedRpc)));
        object man = FormatterServices.GetUninitializedObject(typeof(ZDOMan));
        AccessTools.Field(typeof(ZDOMan), "m_sessionID").SetValue(man, 1L);
        objects.SetValue(null, man);
        ChestDiagnostics.Configure(directory, true, 1L << 20);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        maps.Remove(map);
        compilers.Remove(edits);
        ChestDiagnostics.Disable();
        ChestDiagnostics.Clear();
        DiagnosticReport.Clear();
        fixture.UnpatchSelf();
        net.SetValue(null, previousNet);
        routed.SetValue(null, previousRouted);
        objects.SetValue(null, previousObjects);
    }

    [Test]
    public void ServerAnswersOneReportForPeerPosition()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        Send(7, new Vector3(12, 34, -56));
        Assert.That(
            Ask(7).Contains("## World probe") && !Ask(8).Contains("## World probe"),
            "probe belongs to its sender"
        );
        Send(7, new Vector3(12, 34, -56));
        Assert.That(Ask(7).Contains("position: (12, 34, -56); zone (0, -1)"), "position and its 64 m zone");
        Assert.That(!Ask(7).Contains("## World probe"), "a position answers one request");
        Send(7, new Vector3(float.NaN, 0, 0));
        Assert.That(!Ask(7).Contains("## World probe"), "invalid position ignored");
        Send(7, Vector3.zero);
        var peer = (ZNetPeer)FormatterServices.GetUninitializedObject(typeof(ZNetPeer));
        peer.m_uid = 7;
        DiagnosticReport.PeerDisconnecting(peer);
        Assert.That(!Ask(7).Contains("## World probe"), "position dropped with its peer");
    }

    [Test]
    public void ServerThrottlesRequestedReportsPerPeer()
    {
        const string Throttled = "less than 10 seconds ago";
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        string first = Ask(9);
        string repeat = Request(9);
        string other = Request(10);
        now += 9f;
        string early = Request(9);
        now += 1f;
        string later = Request(9);
        var peer = (ZNetPeer)FormatterServices.GetUninitializedObject(typeof(ZNetPeer));
        peer.m_uid = 9;
        DiagnosticReport.PeerDisconnecting(peer);
        string reconnected = Request(9);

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
        {
            Send(7, Vector3.zero);
            Ask(7);
        }

        using (ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone))
            Assert.That(!Ask(7).Contains("## World probe"), "refused position answered later");
    }

    [Test]
    public void ReportsPartiallyAppliedStoredTerrainEdit()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        const int side = 65;
        const int centre = 32 * side + 32;
        var heights = Enumerable.Repeat(10f, side * side).ToList();
        float[] level = new float[side * side];
        level[centre] = 60;
        map.m_width = 64;
        map.m_scale = 1;
        AccessTools.Field(typeof(Heightmap), "m_heights").SetValue(map, heights);

        AccessTools
            .Field(typeof(Heightmap), "m_buildData")
            .SetValue(
                map,
                new HeightmapBuilder.HMBuildData(Vector3.zero, 64, 1, false, null!)
                {
                    m_baseHeights = Enumerable.Repeat(10f, side * side).ToList(),
                }
            );

        ZNetView view = Fake<ZNetView>();
        var record = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO));
        record.m_uid = new ZDOID(1, ++id);
        record.SetOwnerInternal(123);
        AccessTools.Field(typeof(ZNetView), "m_zdo").SetValue(view, record);

        foreach (
            (string field, object value) in new (string, object)[]
            {
                ("m_size", 64f),
                ("m_width", 64),
                ("m_operations", 3),
                ("m_levelDelta", level),
                ("m_smoothDelta", new float[side * side]),
                ("m_nview", view),
            }
        )
        {
            AccessTools.Field(typeof(TerrainComp), field).SetValue(edits, value);
        }

        maps.Add(map);
        compilers.Add(edits);

        try
        {
            // 8m-capped peer clamps the 60m edit down to 8m
            heights[centre] = 18;
            Send(7, Vector3.zero);
            string text = Ask(7);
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
            heights[centre] = 70;
            Send(7, Vector3.zero);
            text = Ask(7);
            Assert.That(
                text.Contains("applied +60; stored +60")
                    && text.Contains("applied in full")
                    && text.Contains("; 0 LIMITED"),
                "full edit: " + Lines(text, "heightmap")
            );
        }
        finally
        {
            maps.Remove(map);
            compilers.Remove(edits);
        }
    }

    [Test]
    public void NamesModsPatchingTerrainHeightMethods()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        Send(7, Vector3.zero);
        Assert.That(
            Ask(7).Contains("terrain hooks: LevelTerrain none; RaiseTerrain none; ApplyToHeightmap none"),
            "unpatched terrain methods"
        );
        var limits = new Harmony("fixture.height.limits");
        try
        {
            limits.Patch(
                AccessTools.DeclaredMethod(typeof(TerrainComp), "RaiseTerrain"),
                transpiler: new HarmonyMethod(AccessTools.Method(typeof(WorldProbeTests), nameof(Same)))
            );
            Send(7, Vector3.zero);
            Assert.That(
                Ask(7)
                    .Contains(
                        "terrain hooks: LevelTerrain none; RaiseTerrain transpiler fixture.height.limits; "
                            + "ApplyToHeightmap none"
                    ),
                "patched method and owner"
            );
        }
        finally
        {
            limits.UnpatchSelf();
        }
    }

    private static void Send(long sender, Vector3 point)
    {
        var packet = new ZPackage();
        packet.Write(point);
        packet.Write(ZDOID.None);
        Call(typeof(DiagnosticReport), "ReceiveProbe", sender, new ZPackage(packet.GetArray()));
    }

    private static string Ask(long sender)
    {
        now += 60f;
        return Request(sender);
    }

    private static string Request(long sender)
    {
        replies.Clear();
        Call(typeof(DiagnosticReport), "ReceiveRequest", sender, 1L);
        var packet = new ZPackage(((ZPackage)replies.Single()[0]).GetArray());
        packet.ReadLong();
        packet.ReadBool();
        return packet.ReadString();
    }

    private static string Lines(string text, string start) =>
        string.Join(" | ", text.Split('\n').Where(line => line.StartsWith(start, StringComparison.Ordinal)));

    private static object? Call(Type type, string method, params object?[] arguments) =>
        AccessTools.Method(type, method).Invoke(null, arguments);

    private static T Fake<T>()
        where T : UnityEngine.Object
    {
        var value = (T)FormatterServices.GetUninitializedObject(typeof(T));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(value, new IntPtr(++id));
        return value;
    }

    private static void Hook(Harmony harmony, Type type, string method, string prefix, Type[]? arguments = null) =>
        harmony.Patch(
            AccessTools.Method(type, method, arguments),
            prefix: new HarmonyMethod(AccessTools.Method(typeof(WorldProbeTests), prefix))
        );

    private static IEnumerable<CodeInstruction> Same(IEnumerable<CodeInstruction> code) => code;

    private static bool True(ref bool __result)
    {
        __result = true;
        return false;
    }

    private static bool Reply(object[] __2)
    {
        replies.Add(__2);
        return false;
    }

    private static bool OperatingSystem(ref string __result)
    {
        __result = "fixture";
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
