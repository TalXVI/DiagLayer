using System;
using System.Collections.Generic;
using System.Globalization;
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
using static Fakes;

[TestFixture]
public sealed class CompatBridgeTests
{
    private const string Mod = "CrossModCompat";
    private Harmony? fixture;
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
        Hook(fixture, typeof(Component), "get_transform", Fakes.Transform);
        Hook(fixture, typeof(SystemInfo), "get_operatingSystem", Fakes.OperatingSystem);

        player = Fake<Player>();
        AccessTools.Field(typeof(Character), "m_nview").SetValue(player, Fake<ZNetView>());
        AccessTools.Field(typeof(Humanoid), "m_inventory").SetValue(player, new Inventory("player", null, 8, 4));
        AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, player);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        ResetDiagnostics();
        fixture?.UnpatchSelf();
        AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, null);
    }

    [SetUp]
    public void SetUp()
    {
        ResetDiagnostics();
        StubCompatEvents.OnEvent = null;
        StubCompatEvents.OnOperationScope = null;
        StubCompatEvents.OnCraft = null;
        StubCompatEvents.OnOperation = null;
        StubCompatEvents.ChestSettingsSummary = null;
        StubCompatEvents.IsIdleSettled = null;
        StubCompatEvents.IdleSyncStats = null;
        player.GetInventory().GetAllItems().Clear();
    }

    [Test]
    public void WorksWithoutCompatMod()
    {
        Assert.That(
            CompatBridge.PatchOutcomes().StartsWith("DiagLayer ", StringComparison.Ordinal),
            "fallback outcome"
        );
        Assert.That(CompatBridge.ChestSettingsSummary() == null, "no compat settings summary");
        Assert.That(CompatBridge.IdleSyncStats() == null, "no idle sync stats");

        string directory = Sandbox("bridge");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        string report = DiagnosticReport.Snapshot(false, null);
        Assert.That(report.Contains("# DiagLayer diagnostic report"), "report builds");
        Assert.That(report.Contains("server report access "), "base settings present");
    }

    [Test]
    public void IgnoresIncompatibleOrTakenRegistration()
    {
        var infos = new List<string>();
        var warnings = new List<string>();
        using var logs = ScopedOverride.Logs(info: infos.Add, warning: warnings.Add);

        CompatBridge.Attach(typeof(IncompatibleStub));
        Assert.That(warnings.Exists(line => line.Contains("signature did not match")), "mismatch warning logged");

        warnings.Clear();
        using IDisposable? existing = StubCompatEvents.Register(
            (_, _, _, _, _) => { },
            _ => null,
            (_, _, _, _) => null,
            (_, _, _) => null
        );
        CompatBridge.Attach(typeof(StubCompatEvents));
        Assert.That(warnings.Exists(line => line.Contains("already has an observer")), "occupied warning logged");
        Assert.That(infos.Count == 0, "never attached: " + string.Join(" | ", infos));
    }

    [Test]
    public void AttachedBridgeRecordsCraftOperationsEventsAndSettings()
    {
        string directory = Sandbox("bridge");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        StubCompatEvents.ChestSettingsSummary = () =>
            "Crafty range 60 m, leave one False; crafting handoff active; Quick Stack range 10 m, restock range 10 m";
        StubCompatEvents.IsIdleSettled = _ => true;
        StubCompatEvents.IdleSyncStats = () => (true, 4, 12, 20);
        CompatBridge.Attach(typeof(StubCompatEvents));

        Assert.That(CompatBridge.PatchOutcomes() == "Chests, ChestCraft", "outcomes forwarded");
        Assert.That(CompatBridge.IsIdleSettled(null!), "idle state forwarded");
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

        string report = DiagnosticReport.Snapshot(false, null);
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
            logs.Contains("operation-start") && logs.Contains("position=(0, 0, 0)") && logs.Contains("operation-end"),
            "operation start and end recorded"
        );
        Assert.That(report.Contains("Crafty range 60 m"), "compat settings in report");

        CompatBridge.Detach();
        Assert.That(!StubCompatEvents.Occupied, "registration cleared");
    }

    [Test]
    public void FailedCraftIsListedWithItemMovements()
    {
        ChestDiagnostics.Configure(Sandbox("bridge"), false, 1L << 20);
        CompatBridge.Attach(typeof(StubCompatEvents));
        Action<Exception?>? craft = StubCompatEvents.OnCraft?.Invoke(
            player,
            "recipe=output",
            [player.GetInventory()],
            false
        );
        craft?.Invoke(new InvalidOperationException("boom"));
        string report = DiagnosticReport.Snapshot(false, null);
        int movements = report.IndexOf("## Item movements", StringComparison.Ordinal);
        Assert.That(movements, Is.GreaterThan(0));
        Assert.That(
            report.Substring(movements, report.IndexOf("## Recent events", StringComparison.Ordinal) - movements),
            Does.Contain("craft-exception")
        );
    }

    [Test]
    public void OperationRangeIsWrittenTheSameInEveryLanguage()
    {
        string directory = Sandbox("bridge");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        CompatBridge.Attach(typeof(StubCompatEvents));
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            StubCompatEvents.OnOperation?.Invoke("DoQuickStack", player, 10.5f)?.End(null);
            Assert.That(Logs(directory), Does.Contain("range=10.5;"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    public void AttachesToInstalledCrossModCompat()
    {
        Assembly cross = LoadCompat();
        var infos = new List<string>();
        using var logs = ScopedOverride.Logs(info: infos.Add);
        try
        {
            Install(cross);
            CompatBridge.Attach();
            CompatBridge.Detach();
            CompatBridge.Attach();
            Assert.That(
                infos.SequenceEqual(Enumerable.Repeat("DiagLayer: attached to CrossModCompat.CompatEvents.", 2)),
                "attached, detached and attached again: " + string.Join(" | ", infos)
            );
        }
        finally
        {
            Chainloader.PluginInfos.Remove(Mod);
        }
    }

    // Registers the real plugin type the way BepInEx would, without running Awake
    private static void Install(Assembly assembly)
    {
        var plugin = (BaseUnityPlugin)FormatterServices.GetUninitializedObject(assembly.GetType(Mod + ".Plugin", true));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(plugin, new IntPtr(NextId()));
        var info = (PluginInfo)FormatterServices.GetUninitializedObject(typeof(PluginInfo));
        AccessTools.Property(typeof(PluginInfo), nameof(PluginInfo.Instance)).SetValue(info, plugin);
        Chainloader.PluginInfos[Mod] = info;
    }

    private static Assembly LoadCompat()
    {
        string? dll = FindCompatDll();
        if (dll == null)
            Assert.Ignore(Mod + ".dll not built alongside DiagLayer.");

        return Assembly.LoadFrom(dll);
    }

    private static string? FindCompatDll()
    {
        for (
            DirectoryInfo? directory = new FileInfo(typeof(CompatBridgeTests).Assembly.Location).Directory;
            directory != null;
            directory = directory.Parent
        )
        {
            string sibling = Path.Combine(directory.FullName, Mod, "src", Mod, "bin", "Release", "net48", Mod + ".dll");
            if (File.Exists(sibling))
                return sibling;
        }

        return null;
    }
}
