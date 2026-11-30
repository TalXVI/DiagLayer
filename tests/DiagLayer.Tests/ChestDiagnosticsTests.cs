using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Logging;
using DiagLayer;
using HarmonyLib;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class ChestDiagnosticsTests
{
    private static readonly Dictionary<UnityEngine.Object, string> names = [];
    private static readonly Dictionary<int, ItemDrop.ItemData> prototypes = [];
    private static readonly List<ZDO> zdos = [];
    private static ZDOMan man = null!;
    private static Player player = null!;
    private static float now;
    private static uint id = 60000;
    private Harmony? fixture;
    private ZDOMan previousMan = null!;
    private ZNet previousNet = null!;
    private Player previousPlayer = null!;
    private MethodInfo load = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        fixture = new Harmony("DiagLayer.Tests.ChestDiagnostics");
        Hook(fixture, typeof(UnityEngine.Object), "get_name", nameof(Name));
        Hook(fixture, typeof(Component), "get_transform", nameof(Transform));
        Hook(fixture, typeof(Component), "get_gameObject", nameof(GameObject));
        Hook(fixture, typeof(Transform), "get_position", nameof(Position));
        Hook(fixture, typeof(ZNet), "IsServer", nameof(False));
        Hook(fixture, typeof(ZDOMan), "ClientChanged", nameof(Skip));
        Hook(fixture, typeof(ZDOMan), "SetDirtySector", nameof(Skip));
        Hook(fixture, typeof(Container), "UpdateUseVisual", nameof(Skip));
        Hook(fixture, typeof(Time), "get_unscaledTime", nameof(TimeNow));
        Hook(fixture, typeof(SystemInfo), "get_operatingSystem", nameof(OperatingSystem));
        Hook(
            fixture,
            typeof(Inventory),
            "AddItem",
            nameof(Hydrate),
            [typeof(int), typeof(ItemDrop.ItemData), typeof(bool)]
        );
        Hook(fixture, typeof(ZLog), "Log", nameof(Skip), [typeof(object)]);
        Hook(fixture, typeof(ZLog), "LogWarning", nameof(Skip), [typeof(object)]);

        load = AccessTools.Method(typeof(Container), "Load");

        previousMan = ZDOMan.instance;
        previousNet = ZNet.instance;
        previousPlayer = Player.m_localPlayer;
        man = (ZDOMan)FormatterServices.GetUninitializedObject(typeof(ZDOMan));
        AccessTools.Field(typeof(ZDOMan), "s_instance").SetValue(null, man);
        Peer(100);
        AccessTools.Field(typeof(ZNet), "m_instance").SetValue(null, Fake<ZNet>("net"));
        player = Fake<Player>("player");
        SetView(typeof(Player), player, View(100));
        SetView(typeof(Character), player, View(100));
        AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, player);
        AccessTools.Field(typeof(Humanoid), "m_inventory").SetValue(player, new Inventory("player", null, 8, 4));
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        DiagnosticsPatch.Reset();
        ContainerTracker.Reset();
        ChestDiagnostics.Disable();
        ChestDiagnostics.Clear();
        DiagnosticReport.Clear();
        fixture?.UnpatchSelf();
        AccessTools.Field(typeof(ZDOMan), "s_instance").SetValue(null, previousMan);
        AccessTools.Field(typeof(ZNet), "m_instance").SetValue(null, previousNet);
        AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, previousPlayer);
    }

    [SetUp]
    public void SetUp()
    {
        DiagnosticsPatch.Reset();
        ContainerTracker.Reset();
        ChestDiagnostics.Disable();
        ChestDiagnostics.Clear();
        DiagnosticReport.Clear();
        Peer(100);
        now = 0;
        player.GetInventory().GetAllItems().Clear();
    }

    [Test]
    public void FileHashesUpdateAndMissingReportIsUnreadable()
    {
        static string Expected(byte[] data)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        }

        string directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "hash-" + Guid.NewGuid().ToString("N") + ".bin");
        byte[] first = [1, 2, 3, 4];
        byte[] second = [5, 6, 7, 8];
        byte[] longer = [9, 9, 9, 9, 9];
        var written = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        try
        {
            File.WriteAllBytes(path, first);
            File.SetLastWriteTimeUtc(path, written);
            Assert.That(DiagLog.Sha256(path) == Expected(first), "first hash");
            Assert.That(DiagnosticReport.Hash(path) == Expected(first).Substring(0, 16), "report shares the hash");
            File.WriteAllBytes(path, second);
            File.SetLastWriteTimeUtc(path, written.AddSeconds(1));
            Assert.That(DiagLog.Sha256(path) == Expected(second), "new write time rehashes");
            File.WriteAllBytes(path, longer);
            File.SetLastWriteTimeUtc(path, written.AddSeconds(1));
            Assert.That(DiagLog.Sha256(path) == Expected(longer), "new size rehashes");
            File.Delete(path);
            Assert.Throws<FileNotFoundException>(() => DiagLog.Sha256(path));
            Assert.That(DiagnosticReport.Hash(path) == "unreadable", "report marks a missing file unreadable");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void NetworkArrivalsSkipMovingContainerSyncs()
    {
        string directory = Sandbox();
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        DiagnosticsPatch.Install();

        try
        {
            Container chest = Chest(200);
            ZDO zdo = ChestZdo(chest);

            void Arrive(uint revision, Vector3 position)
            {
                var packet = new ZPackage();
                packet.Write(0);
                packet.Write(zdo.m_uid);
                packet.Write((ushort)0);
                packet.Write(revision);
                packet.Write(200L);
                packet.Write(position);
                packet.Write(new ZPackage());
                packet.Write(ZDOID.None);
                AccessTools
                    .Method(typeof(DiagnosticsPatch), "Received")
                    .Invoke(null, [null, new ZPackage(packet.GetArray())]);
            }

            Arrive(zdo.DataRevision + 5, new Vector3(5, 0, 0));
            Arrive(zdo.DataRevision + 7, zdo.GetPosition());

            string[] arrivals = Logs(directory)
                .Split('\n')
                .Where(line => line.Contains("\tnetwork-arrival\t"))
                .ToArray();

            Assert.That(
                arrivals.Length == 1 && arrivals[0].Contains("incoming_data_revision=" + (zdo.DataRevision + 7)),
                "only the static write: " + string.Join(" | ", arrivals)
            );
        }
        finally
        {
            DiagnosticsPatch.Reset();
            ChestDiagnostics.Disable();
        }
    }

    [Test]
    [ClientOnly]
    public void QuickStackBurstsSettleAfterReturns()
    {
        string directory = Sandbox();
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        DiagnosticsPatch.Install();

        try
        {
            static void Changed() =>
                AccessTools.Method(typeof(Inventory), "Changed").Invoke(player.GetInventory(), [false, false]);

            Container remote = Chest(200);
            Payload(remote, "wood", 10);
            load.Invoke(remote, null);
            player.GetInventory().GetAllItems().Add(Item("wood", 15));

            Container[] first = ItemLedger.BeginOperation("DoQuickStack", player, [remote], []);
            foreach (Container chest in first)
                ChestDiagnostics.Record("operation-chest", chest);

            player.GetInventory().GetAllItems().Clear();
            ItemLedger.EndOperation(player);

            Container[] second = ItemLedger.BeginOperation("DoQuickStack", player, [remote], []);
            foreach (Container chest in second)
                ChestDiagnostics.Record("operation-chest", chest);

            ItemLedger.EndOperation(player);

            // Owner takes 5, MUC bounces the other 10 back
            Payload(remote, "wood", 15);
            load.Invoke(remote, null);
            player.GetInventory().GetAllItems().Add(Item("wood", 10));
            Changed();
            now = 1;
            ItemLedger.Tick();
            Assert.That(
                Logs(directory).Contains("player-items") && Logs(directory).Contains("delta=wood:q1:w0=+10"),
                "return recorded"
            );
            Assert.That(!Logs(directory).Contains("operation-settled"), "burst waits for quiet");
            now = 4;
            ItemLedger.Tick();
            string settled = Logs(directory);
            Assert.That(
                settled.Contains("operations=2(DoQuickStack)")
                    && settled.Contains("player_delta=wood:q1:w0=-5")
                    && settled.Contains("wood:q1:w0=+5")
                    && settled.Contains("unaccounted=none"),
                "balanced burst: " + settled.Split('\n').LastOrDefault(line => line.Contains("operation-settled"))
            );
            Assert.That(
                settled.Split('\n').Count(line => line.Contains("\toperation-chest\t")) == 1,
                "chest state recorded once per burst"
            );

            // Owner ghosts us: items left player inv and never landed in a chest
            ItemLedger.BeginOperation("DoQuickStack", player, [remote], []);
            player.GetInventory().GetAllItems().Clear();
            ItemLedger.EndOperation(player);
            now = 8;
            ItemLedger.Tick();
            string text = DiagnosticReport.Build(false);
            Assert.That(
                text.Contains("WARNING operation-settled") && text.Contains("unaccounted=wood:q1:w0=-10"),
                "lost items flagged"
            );
            ChestDiagnostics.Mark("tester", "wood gone");
            text = DiagnosticReport.Build(false);
            Assert.That(
                text.Contains("Item movements in the 20 minutes before:") && text.Contains("## Item movements"),
                "marker keeps item movements"
            );

            Container own = Chest(100);
            own.SetInUse(true);
            own.SetInUse(true);
            own.SetInUse(true);
            Assert.That(
                Logs(directory).Split('\n').Count(line => line.Contains("\topen-use\t")) == 1,
                "repeated opens recorded once"
            );
        }
        finally
        {
            DiagnosticsPatch.Reset();
            ChestDiagnostics.Disable();
        }
    }

    [Test]
    [ClientOnly]
    public void SettledBurstNamesNearestChestBeyondRange()
    {
        string directory = Sandbox();
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        DiagnosticsPatch.Install();

        try
        {
            Container Placed(float x)
            {
                Container chest = Chest(100);
                Payload(chest, "silverore", 5);
                load.Invoke(chest, null);
                AccessTools.Field(typeof(ZDO), "m_position").SetValue(ChestZdo(chest), new Vector3(x, 0, 0));
                return chest;
            }

            Container near = Placed(50);
            Container far = Placed(80);
            player.GetInventory().GetAllItems().Add(Item("silverore", 7));
            ItemLedger.BeginOperation("DoQuickStack", player, [], [(near, 50f), (far, 80f)]);
            ItemLedger.EndOperation(player);
            now = 4;
            ItemLedger.Tick();

            string settled =
                Logs(directory).Split('\n').LastOrDefault(line => line.Contains("\toperation-settled\t")) ?? "";

            Assert.That(
                settled.Contains("beyond_range=silverore " + ChestZdo(near).m_uid + " 50m")
                    && !settled.Contains(ChestZdo(far).m_uid.ToString()),
                "nearest out-of-range chest named: " + settled
            );
        }
        finally
        {
            DiagnosticsPatch.Reset();
            ChestDiagnostics.Disable();
        }
    }

    [Test]
    public void DiagnosticsCaptureOwnerLossArrivalsAndSaves()
    {
        string directory = Sandbox();
        ChestDiagnostics.Configure(directory, false, 2400L);
        DiagnosticsPatch.Install();

        try
        {
            Container chest = Chest(100);
            chest.SetInUse(true);
            ChestZdo(chest).SetOwner(200);
            AccessTools.Field(typeof(Container), "m_inUse").SetValue(chest, false);
            Payload(chest, "wood", 10);
            load.Invoke(chest, null);
            string records = Logs(directory);
            Assert.That(
                records.Contains("inventory-refreshed")
                    && records.Contains("wood:q1:w0=10")
                    && records.Contains("from=100;to=200"),
                "actionable state records"
            );

            MethodInfo received = AccessTools.Method(typeof(DiagnosticsPatch), "Received");
            var packet = new ZPackage();
            packet.Write(0);
            packet.Write(ChestZdo(chest).m_uid);
            packet.Write((ushort)4);
            packet.Write(ChestZdo(chest).DataRevision + 1);
            packet.Write(300L);
            packet.Write(Vector3.zero);
            packet.Write(new ZPackage());
            packet.Write(ZDOID.None);
            var arrival = new ZPackage(packet.GetArray());
            received.Invoke(null, [null, arrival]);
            Assert.That(
                arrival.GetPos() == 0
                    && Logs(directory).Contains("incoming_owner=300")
                    && Logs(directory).Contains("applies_data=True"),
                "arrival evidence"
            );

            var truncated = new ZPackage();
            truncated.Write(1);
            var broken = new ZPackage(truncated.GetArray());
            received.Invoke(null, [null, broken]);
            Assert.That(
                broken.GetPos() == 0 && Logs(directory).Contains("diagnostics-hook-error"),
                "malformed packet contained"
            );

            AccessTools.Method(typeof(Container), "Save").Invoke(chest, null);
            ChestDiagnostics.Mark("tester", "chest showed old items");

            for (int i = 0; i < 2; i++)
                DiagnosticReport.Capture(
                    "OtherMod",
                    LogLevel.Error,
                    "NullReferenceException: boom\n  at Other.Method ()"
                );

            DiagnosticReport.Capture("DiagLayer", LogLevel.Info, "DiagLayer: APPLIED; fixture");
            DiagnosticReport.Capture("DeepNorthCompat", LogLevel.Info, "Chests: APPLIED; fixture");
            var hello = new ZPackage();
            hello.Write("Chests");
            hello.Write(true);
            AccessTools
                .Method(typeof(DiagnosticReport), "ReceiveHello")
                .Invoke(null, [1L, new ZPackage(hello.GetArray())]);

            string text = DiagnosticReport.Build(false);
            Assert.That(
                text.Contains("PROBLEM NON_OWNER_WRITE")
                    && text.Contains("stack: ")
                    && text.Contains("from=100;to=200"),
                "non-owner save with its caller and chest history"
            );
            Assert.That(
                text.Contains("tester: chest showed old items")
                    && text.Contains("from OtherMod, 2x")
                    && text.Contains("DiagLayer: APPLIED; fixture")
                    && text.Contains("Chests: APPLIED; fixture"),
                "marker, deduplicated error and captured logs"
            );
            Assert.That(text.Contains("server-hello") && text.Contains("Server: Chests"), "server hello");
            Assert.That(ReportUpload.ServerAccepts, "server upload capability");

            string reports = Path.Combine(directory, "reports");
            DiagnosticReport.Prewarm();
            Assert.That(
                !Directory.Exists(reports) || Directory.GetFiles(reports).Length == 0,
                "startup prewarm saves no report"
            );
            DiagnosticReport.WorldShutdown();
            Assert.That(
                File.Exists(Path.Combine(directory, "reports", "DiagLayer-report-client-latest.md")),
                "latest report saved"
            );

            for (int i = 0; i < 25; i++)
            {
                string old = Path.Combine(
                    directory,
                    "DiagLayer-events-client-20200101T000000-" + i.ToString("x12") + "-001.tsv"
                );

                File.WriteAllText(old, "#\n");
                File.SetLastWriteTimeUtc(old, new DateTime(2020, 1, 1).AddMinutes(i));
            }

            for (int i = 0; i < 400; i++)
                ChestDiagnostics.Record("rotation-test", chest, "record=" + i, Severity.Info, "");

            ChestDiagnostics.Close();
            string session = ChestDiagnostics.Session;
            FileInfo[] files = new DirectoryInfo(directory).GetFiles("DiagLayer-events-client-*.tsv");
            FileInfo[] current = files.Where(file => file.Name.Contains("-" + session + "-")).ToArray();
            Assert.That(
                files.Select(file => file.Name.Split('-')[4]).Distinct().Count() == 20,
                "newest sessions retained"
            );
            Assert.That(
                current.Length == 17
                    && Array.Exists(current, file => file.Name.EndsWith("-001.tsv"))
                    && files.All(file => file.Length <= 2400),
                "parts bounded, start kept"
            );
        }
        finally
        {
            DiagnosticsPatch.Reset();
            ChestDiagnostics.Disable();
        }

        ChestDiagnostics.Configure(directory, true, 2400L);
        ChestDiagnostics.Close();
        Assert.That(Directory.GetFiles(directory, "*server*.tsv").Length == 1, "server directory role");
        ChestDiagnostics.Disable();
    }

    private static string Sandbox() =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox", "chest-logs-" + Guid.NewGuid().ToString("N"));

    private static string ReadLog(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd();
    }

    private static string Logs(string directory) =>
        string.Join("", Directory.GetFiles(directory, "*.tsv").Select(ReadLog));

    private static void Peer(long peer)
    {
        AccessTools.Field(typeof(ZDOMan), "m_sessionID").SetValue(man, peer);

        foreach (ZDO zdo in zdos)
            zdo.SetOwnerInternal(zdo.GetOwner());
    }

    private static T Fake<T>(string name)
        where T : UnityEngine.Object
    {
        var value = (T)FormatterServices.GetUninitializedObject(typeof(T));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(value, new IntPtr(++id));
        names[value] = name;
        return value;
    }

    private static void SetView(Type type, object target, ZNetView view) =>
        AccessTools.Field(type, "m_nview").SetValue(target, view);

    private static ZNetView View(long owner)
    {
        ZNetView view = Fake<ZNetView>("view");
        var zdo = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO));
        zdo.m_uid = new ZDOID(100, ++id);
        zdo.SetOwner(owner);
        zdos.Add(zdo);
        zdo.Set(ZDOVars.s_playerID, 700L);
        AccessTools.Field(typeof(ZNetView), "m_zdo").SetValue(view, zdo);
        FieldInfo functions = AccessTools.Field(typeof(ZNetView), "m_functions");
        functions.SetValue(view, Activator.CreateInstance(functions.FieldType));
        return view;
    }

    private static ZDO ChestZdo(Container chest) =>
        ((ZNetView)AccessTools.Field(typeof(Container), "m_nview").GetValue(chest)).GetZDO();

    private static Container Chest(long owner)
    {
        Container chest = Fake<Container>("chest");
        SetView(typeof(Container), chest, View(owner));
        AccessTools.Field(typeof(Container), "m_inventory").SetValue(chest, new Inventory("chest", null, 5, 3));
        AccessTools.Field(typeof(Container), "m_width").SetValue(chest, 5);
        AccessTools.Field(typeof(Container), "m_height").SetValue(chest, 3);
        AccessTools.Field(typeof(Container), "m_lastRevision").SetValue(chest, uint.MaxValue);
        AccessTools.Field(typeof(Container), "m_privacy").SetValue(chest, Container.PrivacySetting.Public);
        chest.m_openEffects = new EffectList();
        chest.m_closeEffects = new EffectList();
        ContainerTracker.Track(chest);
        return chest;
    }

    private static ItemDrop.ItemData Item(string name, int amount)
    {
        var item = new ItemDrop.ItemData
        {
            m_shared = new ItemDrop.ItemData.SharedData
            {
                m_name = name,
                m_maxStackSize = 50,
                m_maxQuality = 3,
            },
            m_stack = amount,
            m_quality = 1,
            m_gridPos = new Vector2i(0, 0),
            m_dropPrefab = Fake<GameObject>(name),
        };

        prototypes[name.GetStableHashCode()] = item;
        return item;
    }

    private static void Payload(Container chest, string name, int count)
    {
        var inventory = new Inventory("payload", null, 5, 3);
        inventory.GetAllItems().Add(Item(name, count));
        var packet = new ZPackage();
        inventory.Save(packet);
        ChestZdo(chest).Set(ZDOVars.s_items, packet.GetArray());
    }

    private static void Hook(Harmony harmony, Type type, string method, string prefix, Type[]? arguments = null) =>
        harmony.Patch(
            AccessTools.Method(type, method, arguments),
            prefix: new HarmonyMethod(AccessTools.Method(typeof(ChestDiagnosticsTests), prefix))
        );

    private static bool Skip() => false;

    private static bool False(ref bool __result)
    {
        __result = false;
        return false;
    }

    private static bool Name(UnityEngine.Object __instance, ref string __result)
    {
        __result = names.TryGetValue(__instance, out string? name) ? name : "fixture";
        return false;
    }

    private static bool Transform(ref Transform __result)
    {
        __result = Fake<Transform>("transform");
        return false;
    }

    private static bool GameObject(Component __instance, ref GameObject __result)
    {
        __result = Fake<GameObject>(names[__instance]);
        return false;
    }

    private static bool Position(ref Vector3 __result)
    {
        __result = Vector3.zero;
        return false;
    }

    private static bool TimeNow(ref float __result)
    {
        __result = now;
        return false;
    }

    private static bool OperatingSystem(ref string __result)
    {
        __result = "offline";
        return false;
    }

    private static bool Hydrate(Inventory __instance, int __0, ItemDrop.ItemData __1, ref bool __result)
    {
        ItemDrop.ItemData prototype = prototypes[__0];
        __1.m_shared = prototype.m_shared;
        __1.m_dropPrefab = prototype.m_dropPrefab;
        __instance.GetAllItems().Add(__1);
        __result = true;
        return false;
    }
}
