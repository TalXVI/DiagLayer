using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx;
using BepInEx.Bootstrap;
using DiagLayer;
using HarmonyLib;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class CompatBridgeTests
{
    private static uint id = 70000;
    private static float now;
    private Harmony? fixture;
    private Player? previousPlayer;
    private Player player = null!;

    private static class StubCompatEvents
    {
        private sealed class Registration : IDisposable
        {
            private readonly Action clear;

            internal Registration(Action clear) => this.clear = clear;

            public void Dispose() => clear();
        }

        internal static Action<string, Container?, string, int, string>? OnEvent;
        internal static Func<string, Action?>? OnOperationScope;
        internal static Func<Player, string, IReadOnlyList<Inventory>, bool, Action<Exception?>?>? OnCraft;

        internal static Func<
            string,
            Player,
            float,
            (
                Action<IReadOnlyList<Container>, IReadOnlyList<(Container Chest, float Distance)>> TrackChests,
                Action<Exception?> End
            )?
        >? OnOperation;

        internal static bool Occupied => OnEvent != null;

        public static IDisposable? Register(
            Action<string, Container?, string, int, string> onEvent,
            Func<string, Action?> onOperationScope,
            Func<Player, string, IReadOnlyList<Inventory>, bool, Action<Exception?>?> onCraft,
            Func<
                string,
                Player,
                float,
                (
                    Action<IReadOnlyList<Container>, IReadOnlyList<(Container Chest, float Distance)>> TrackChests,
                    Action<Exception?> End
                )?
            > onOperation
        )
        {
            if (Occupied)
                return null;

            OnEvent = onEvent;
            OnOperationScope = onOperationScope;
            OnCraft = onCraft;
            OnOperation = onOperation;
            return new Registration(() =>
            {
                if (ReferenceEquals(OnEvent, onEvent))
                {
                    OnEvent = null;
                    OnOperationScope = null;
                    OnCraft = null;
                    OnOperation = null;
                }
            });
        }

        public static string PatchOutcomes() => "Chests, ChestCraft";

        public static Func<string>? ChestSettingsSummary { get; set; }
        public static Func<ZSyncTransform, bool>? IsIdleSettled { get; set; }
        public static Func<(bool Active, int Settled, long Skipped, long Checked)>? IdleSyncStats { get; set; }
    }

    private static class IncompatibleStub
    {
        public static void Register(Action<string> _) { }
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        fixture = new Harmony("DiagLayer.Tests.CompatBridge");
        Hook(fixture, typeof(Component), "get_transform", nameof(Transform));
        Hook(fixture, typeof(Transform), "get_position", nameof(Position));
        Hook(fixture, typeof(Player), "GetCurrentCraftingStation", nameof(NoStation));
        Hook(fixture, typeof(Time), "get_unscaledTime", nameof(TimeNow));
        Hook(fixture, typeof(SystemInfo), "get_operatingSystem", nameof(OperatingSystem));

        previousPlayer = Player.m_localPlayer;
        player = Fake<Player>();
        ZNetView view = Fake<ZNetView>();
        var zdo = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO));
        zdo.m_uid = new ZDOID(100, ++id);
        AccessTools.Field(typeof(ZNetView), "m_zdo").SetValue(view, zdo);
        AccessTools.Field(typeof(Player), "m_nview").SetValue(player, view);
        AccessTools.Field(typeof(Character), "m_nview").SetValue(player, view);
        AccessTools.Field(typeof(Player), "m_name").SetValue(player, "tester");
        AccessTools.Field(typeof(Humanoid), "m_inventory").SetValue(player, new Inventory("player", null, 8, 4));
        AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, player);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        CompatBridge.Detach();
        ChestDiagnostics.Disable();
        ChestDiagnostics.Clear();
        DiagnosticReport.Clear();
        fixture?.UnpatchSelf();
        AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, previousPlayer);
    }

    [SetUp]
    public void SetUp()
    {
        CompatBridge.Detach();
        StubCompatEvents.OnEvent = null;
        StubCompatEvents.OnOperationScope = null;
        StubCompatEvents.OnCraft = null;
        StubCompatEvents.OnOperation = null;
        StubCompatEvents.ChestSettingsSummary = null;
        StubCompatEvents.IsIdleSettled = null;
        StubCompatEvents.IdleSyncStats = null;
        ChestDiagnostics.Disable();
        ChestDiagnostics.Clear();
        DiagnosticReport.Clear();
        now = 0;
        player.GetInventory().GetAllItems().Clear();
    }

    [Test]
    public void WorksWithoutCompatMod()
    {
        Assert.That(!CompatBridge.Attached, "detached by default");
        Assert.That(
            CompatBridge.PatchOutcomes().StartsWith("DiagLayer ", StringComparison.Ordinal),
            "fallback outcome"
        );
        Assert.That(CompatBridge.ChestSettingsSummary() == null, "no compat settings summary");
        Assert.That(CompatBridge.IdleSyncStats() == null, "no idle sync stats");

        string directory = Sandbox();
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        try
        {
            string report = DiagnosticReport.Build(false);
            Assert.That(report.Contains("# DiagLayer diagnostic report"), "report builds");
            Assert.That(report.Contains("server report access "), "base settings present");
        }
        finally
        {
            ChestDiagnostics.Disable();
        }
    }

    [Test]
    public void IgnoresIncompatibleOrTakenRegistration()
    {
        var warnings = new List<string>();
        using var logs = LogScope.Capture(warning: warnings.Add);

        CompatBridge.Attach(typeof(IncompatibleStub));
        Assert.That(!CompatBridge.Attached, "did not attach to incompatible type");
        Assert.That(warnings.Exists(line => line.Contains("signature did not match")), "mismatch warning logged");

        warnings.Clear();
        using IDisposable? existing = StubCompatEvents.Register(
            (_, _, _, _, _) => { },
            _ => null,
            (_, _, _, _) => null,
            (_, _, _) => null
        );
        CompatBridge.Attach(typeof(StubCompatEvents));
        Assert.That(!CompatBridge.Attached, "did not displace existing observer");
        Assert.That(StubCompatEvents.Occupied, "existing observer remained installed");
        Assert.That(warnings.Exists(line => line.Contains("already has an observer")), "occupied warning logged");
    }

    [Test]
    public void AttachedBridgeRecordsCraftOperationsEventsAndSettings()
    {
        string directory = Sandbox();
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        StubCompatEvents.ChestSettingsSummary = () =>
            "Crafty range 60 m, leave one False; crafting handoff active; Quick Stack range 10 m, restock range 10 m";
        StubCompatEvents.IdleSyncStats = () => (true, 4, 12, 20);
        CompatBridge.Attach(typeof(StubCompatEvents));

        try
        {
            Assert.That(CompatBridge.Attached, "bridge attached");
            Assert.That(CompatBridge.PatchOutcomes() == "Chests, ChestCraft", "outcomes forwarded");
            Assert.That(CompatBridge.IdleSyncStats() == (true, 4, 12, 20), "idle sync stats forwarded");

            Action? endScope = StubCompatEvents.OnOperationScope?.Invoke("craft");
            StubCompatEvents.OnEvent?.Invoke("local-use-release", null, "MUC-non-owner-refresh", 1, "");
            endScope?.Invoke();
            Assert.That(ChestDiagnostics.Operation == "", "scope restored");

            var chestInventory = new Inventory("chest", null, 5, 3);
            chestInventory.GetAllItems().Add(Item("wood", 10));

            Action<Exception?>? freeCraft = StubCompatEvents.OnCraft?.Invoke(
                player,
                "recipe=output;quality=1;multiplier=1;single_ingredient=False",
                [player.GetInventory(), chestInventory],
                false
            );
            player.GetInventory().GetAllItems().Add(Item("output", 1));
            freeCraft?.Invoke(null);

            Action<Exception?>? balancedCraft = StubCompatEvents.OnCraft?.Invoke(
                player,
                "recipe=output;quality=1;multiplier=1;single_ingredient=False",
                [player.GetInventory(), chestInventory],
                false
            );
            chestInventory.GetAllItems().Single().m_stack = 5;
            player.GetInventory().GetAllItems().Add(Item("output", 1));
            balancedCraft?.Invoke(null);

            (
                Action<IReadOnlyList<Container>, IReadOnlyList<(Container Chest, float Distance)>> TrackChests,
                Action<Exception?> End
            )? op = StubCompatEvents.OnOperation?.Invoke("DoQuickStack", player, 10f);
            Assert.That(op != null && ChestDiagnostics.Operation == "DoQuickStack", "operation started before refresh");
            op!.Value.TrackChests([], []);
            op.Value.End(null);
            Assert.That(ChestDiagnostics.Operation == "", "operation scope restored");
            now = 4;
            ItemLedger.Tick();

            string report = DiagnosticReport.Build(false);
            string logs = Logs(directory);
            Assert.That(
                report.Contains("PROBLEM craft-output-without-consumption") && report.Contains("delta=output:q1:w0=+1"),
                "free craft flagged"
            );
            Assert.That(logs.Contains("craft-result") && logs.Contains("wood:q1:w0=-5"), "balanced craft logged");
            Assert.That(
                report.Contains("WARNING local-use-release") && report.Contains("[craft]"),
                "scoped event recorded"
            );
            Assert.That(
                logs.Contains("operation-start")
                    && logs.Contains("position=(0, 0, 0)")
                    && logs.Contains("operation-end"),
                "operation start and end recorded"
            );
            Assert.That(report.Contains("Crafty range 60 m"), "compat settings in report");
        }
        finally
        {
            CompatBridge.Detach();
            ChestDiagnostics.Disable();
        }

        Assert.That(!CompatBridge.Attached, "detached cleanly");
        Assert.That(!StubCompatEvents.Occupied, "registration cleared");
    }

    [Test]
    public void AttachesToRealCrossModCompatAssemblyWhenPresent() => AttachesToRealAssembly("CrossModCompat");

    [Test]
    public void AttachesToRealDeepNorthCompatAssemblyWhenPresent() => AttachesToRealAssembly("DeepNorthCompat");

    [Test]
    public void AttachPrefersCrossModCompatOverDeepNorthCompat()
    {
        Assembly cross = LoadCompat("CrossModCompat");
        Assembly deep = LoadCompat("DeepNorthCompat");
        var infos = new List<string>();
        using var logs = LogScope.Capture(info: infos.Add);
        try
        {
            Install("DeepNorthCompat", deep);
            Install("CrossModCompat", cross);
            CompatBridge.Attach();
            Assert.That(
                CompatBridge.Attached && infos.Contains("DiagLayer: attached to CrossModCompat.CompatEvents."),
                "attached to CrossModCompat when both are installed"
            );
        }
        finally
        {
            CompatBridge.Detach();
            Chainloader.PluginInfos.Remove("CrossModCompat");
            Chainloader.PluginInfos.Remove("DeepNorthCompat");
        }
    }

    [Test]
    public void AttachFallsBackToDeepNorthCompat()
    {
        Assembly deep = LoadCompat("DeepNorthCompat");
        var infos = new List<string>();
        using var logs = LogScope.Capture(info: infos.Add);
        try
        {
            Install("DeepNorthCompat", deep);
            CompatBridge.Attach();
            Assert.That(
                CompatBridge.Attached && infos.Contains("DiagLayer: attached to DeepNorthCompat.CompatEvents."),
                "attached to DeepNorthCompat when CrossModCompat is missing"
            );
        }
        finally
        {
            CompatBridge.Detach();
            Chainloader.PluginInfos.Remove("DeepNorthCompat");
        }
    }

    private static void AttachesToRealAssembly(string mod)
    {
        Type? eventsType = LoadCompat(mod).GetType(mod + ".CompatEvents", throwOnError: false);
        Assert.That(eventsType != null, "CompatEvents type exists in " + mod + ".dll");

        CompatBridge.Attach(eventsType!);
        try
        {
            Assert.That(CompatBridge.Attached, "attached to real " + mod + ".CompatEvents");
        }
        finally
        {
            CompatBridge.Detach();
        }

        Assert.That(!CompatBridge.Attached, "detached from real " + mod + ".CompatEvents");
    }

    // Registers the real plugin type the way BepInEx would, without running Awake
    private static void Install(string mod, Assembly assembly)
    {
        var plugin = (BaseUnityPlugin)
            FormatterServices.GetUninitializedObject(assembly.GetType(mod + ".Plugin", true)!);
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(plugin, new IntPtr(++id));
        var info = (PluginInfo)FormatterServices.GetUninitializedObject(typeof(PluginInfo));
        AccessTools.Property(typeof(PluginInfo), nameof(PluginInfo.Instance)).SetValue(info, plugin);
        Chainloader.PluginInfos[mod] = info;
    }

    private static Assembly LoadCompat(string mod)
    {
        string? dll = FindCompatDll(mod);
        if (dll == null)
            Assert.Ignore(mod + ".dll not built alongside DiagLayer.");

        return Assembly.LoadFrom(dll!);
    }

    private static string? FindCompatDll(string mod)
    {
        for (
            DirectoryInfo? directory = new FileInfo(typeof(CompatBridgeTests).Assembly.Location).Directory;
            directory != null;
            directory = directory.Parent
        )
        {
            string sibling = Path.Combine(directory.FullName, mod, "src", mod, "bin", "Release", "net48", mod + ".dll");
            if (File.Exists(sibling))
                return sibling;
        }

        return null;
    }

    private static string Sandbox() =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox", "bridge-" + Guid.NewGuid().ToString("N"));

    private static string Logs(string directory) =>
        string.Join(
            "",
            Directory
                .GetFiles(directory, "*.tsv")
                .Select(path =>
                {
                    using var reader = new StreamReader(
                        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                    );
                    return reader.ReadToEnd();
                })
        );

    private static ItemDrop.ItemData Item(string name, int amount) =>
        new ItemDrop.ItemData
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
        };

    private static T Fake<T>()
        where T : UnityEngine.Object
    {
        var value = (T)FormatterServices.GetUninitializedObject(typeof(T));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(value, new IntPtr(++id));
        return value;
    }

    private static void Hook(Harmony harmony, Type type, string method, string prefix) =>
        harmony.Patch(
            AccessTools.Method(type, method),
            prefix: new HarmonyMethod(AccessTools.Method(typeof(CompatBridgeTests), prefix))
        );

    private static bool Transform(ref Transform __result)
    {
        __result = Fake<Transform>();
        return false;
    }

    private static bool Position(ref Vector3 __result)
    {
        __result = Vector3.zero;
        return false;
    }

    private static bool NoStation(ref CraftingStation __result)
    {
        __result = null!;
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
}
