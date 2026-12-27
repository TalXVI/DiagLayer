using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using BepInEx.Logging;
using DiagLayer;
using HarmonyLib;
using NUnit.Framework;
using UnityEngine;
using static Fakes;

[TestFixture]
public sealed class ChestDiagnosticsTests
{
    private static readonly Dictionary<UnityEngine.Object, string> names = [];
    private static readonly Dictionary<int, ItemDrop.ItemData> prototypes = [];
    private static Player player = null!;
    private static float now;
    private static int idsLeft;
    private Harmony? fixture;
    private MethodInfo load = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        fixture = new Harmony("DiagLayer.Tests.ChestDiagnostics");
        Hook(fixture, typeof(UnityEngine.Object), "get_name", Name);
        Hook(fixture, typeof(Component), "get_transform", Fakes.Transform);
        Hook(fixture, typeof(ZNet), "IsServer", False);
        Hook(fixture, typeof(ZDOMan), "ClientChanged", Skip);
        Hook(fixture, typeof(ZDOMan), "SetDirtySector", Skip);
        Hook(fixture, typeof(Container), "UpdateUseVisual", Skip);
        Hook(fixture, typeof(Time), "get_unscaledTime", TimeNow);
        Hook(fixture, typeof(SystemInfo), "get_operatingSystem", Fakes.OperatingSystem);
        Hook(fixture, typeof(Inventory), "AddItem", Hydrate, [typeof(int), typeof(ItemDrop.ItemData), typeof(bool)]);

        load = AccessTools.Method(typeof(Container), "Load");

        var man = (ZDOMan)FormatterServices.GetUninitializedObject(typeof(ZDOMan));
        AccessTools.Field(typeof(ZDOMan), "s_instance").SetValue(null, man);
        AccessTools.Field(typeof(ZDOMan), "m_sessionID").SetValue(man, 100L);
        ZNet net = Fake<ZNet>();
        AccessTools.Field(typeof(ZNet), "m_peers").SetValue(net, new List<ZNetPeer>());
        AccessTools.Field(typeof(ZNet), "m_instance").SetValue(null, net);
        player = Fake<Player>();
        SetView(typeof(Character), player, View(100));
        AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, player);
        AccessTools.Field(typeof(Humanoid), "m_inventory").SetValue(player, new Inventory("player", null, 8, 4));
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        ResetDiagnostics();
        fixture?.UnpatchSelf();
        AccessTools.Field(typeof(ZDOMan), "s_instance").SetValue(null, null);
        AccessTools.Field(typeof(ZNet), "m_instance").SetValue(null, null);
        AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, null);
    }

    [SetUp]
    public void SetUp()
    {
        ResetDiagnostics();
        now = 0;
        player.GetInventory().GetAllItems().Clear();
    }

    [Test]
    public void FileHashesUpdateAndMissingReportIsUnreadable()
    {
        const string First = "9F64A747E1B97F131FABB6B447296C9B6F0201E79FB3C5356E6C77E89B6A806A";
        const string Second = "55E5509F8052998294266EE5B50CB592938191FB5D67F73CAC2E60B0276B1BDD";
        const string Longer = "E69E434F5FC3B1B17648F5E5B96E60FC4430CB16773F3BF4CEBB7F3007600944";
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
            Assert.That(DiagLog.Sha256(path) == First, "first hash");
            Assert.That(DiagnosticReport.Hash(path) == "9F64A747E1B97F13", "report shares the hash");
            File.WriteAllBytes(path, second);
            File.SetLastWriteTimeUtc(path, written.AddSeconds(1));
            Assert.That(DiagLog.Sha256(path) == Second, "new write time rehashes");
            File.WriteAllBytes(path, longer);
            File.SetLastWriteTimeUtc(path, written.AddSeconds(1));
            Assert.That(DiagLog.Sha256(path) == Longer, "new size rehashes");
            File.Delete(path);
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
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        ZDO zdo = ChestZdo(Chest(200));

        Arrive(zdo, 0, zdo.DataRevision + 5, 200, new Vector3(5, 0, 0));
        Arrive(zdo, 0, zdo.DataRevision + 7, 200, zdo.GetPosition());
        Arrive(zdo, 0, zdo.DataRevision + 9, 300, new Vector3(5, 0, 0));

        string[] arrivals = Logs(directory).Split('\n').Where(line => line.Contains("\tnetwork-arrival\t")).ToArray();

        Assert.That(
            arrivals.Length == 2
                && arrivals[0].Contains("incoming_data_revision=" + (zdo.DataRevision + 7))
                && arrivals[1].Contains("incoming_owner=300"),
            "only the static write and the owner change: " + string.Join(" | ", arrivals)
        );
    }

    [Test]
    public void ArrivalObserverRestoresTheCursorItWasGiven()
    {
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        ZDO first = ChestZdo(Chest(200));
        ZDO second = ChestZdo(Chest(200));

        // Bytes in front, so putting the cursor back at zero isn't good enough
        var packet = new ZPackage();
        packet.Write(77);
        packet.Write(0);
        WriteRecord(packet, first, 0, first.DataRevision + 1, 300, Vector3.zero, 0);
        WriteRecord(packet, second, 0, second.DataRevision + 1, 300, Vector3.zero, 0);
        packet.Write(ZDOID.None);
        Observe(packet);
        Assert.That(
            Logs(directory).Contains(first.m_uid.ToString()) && Logs(directory).Contains(second.m_uid.ToString()),
            "both records seen"
        );
        Assert.That(!Logs(directory).Contains("diagnostics-hook-error"), "valid packet");

        var truncated = new ZPackage();
        truncated.Write(77);
        truncated.Write(1);
        Observe(truncated);

        // One byte past the end, then as far past it as a length can go
        foreach (int size in new[] { 1, int.MaxValue })
        {
            packet = new ZPackage();
            packet.Write(77);
            packet.Write(0);
            WriteRecord(packet, first, 0, first.DataRevision, 200, Vector3.zero, size);
            Observe(packet);
        }

        // Faults are only logged once per hook, so this covers all three
        Assert.That(Logs(directory).Contains("RPC_ZDOData: "), "malformed packets reported");

        static void Observe(ZPackage packet)
        {
            byte[] bytes = packet.GetArray();
            var received = new ZPackage(bytes);
            received.SetPos(4);
            Call(typeof(DiagnosticsPatch), "Received", null, received);
            Assert.That(received.GetPos() == 4 && received.GetArray().SequenceEqual(bytes), "packet left as it was");
        }
    }

    [TestCase(-42)]
    [TestCase(int.MinValue)]
    public void NegativeRecordLengthStopsTheObserverAndLeavesThePacketAlone(int size)
    {
        var guard = new Harmony("DiagLayer.Tests.ChestDiagnostics.Loop");
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        ZDO zdo = ChestZdo(Chest(200));
        var packet = new ZPackage();
        packet.Write(77);
        packet.Write(0);

        // The first record is fine, the second one lies about its length. -42 is exactly one record back.
        foreach (int length in new[] { 0, size })
            WriteRecord(packet, zdo, 0, zdo.DataRevision + 1, 300, Vector3.zero, length);

        byte[] sent = packet.GetArray();
        var arrival = new ZPackage(sent);
        arrival.SetPos(4);

        try
        {
            // Two records need three IDs. Cut a loop that never ends short instead of hanging the whole run.
            idsLeft = 10;
            Hook(guard, typeof(ZPackage), "ReadZDOID", CountId);
            Call(typeof(DiagnosticsPatch), "Received", null, arrival);
        }
        finally
        {
            guard.UnpatchSelf();
        }

        Assert.That(idsLeft, Is.Not.Zero, "observer went around in circles");
        Assert.That(arrival.GetPos() == 4 && arrival.GetArray().SequenceEqual(sent), "packet left as it was");
        Assert.That(
            Logs(directory).Split('\n').Count(line => line.Contains("\tnetwork-arrival\t")),
            Is.EqualTo(1),
            "the good record in front is still logged"
        );
    }

    [Test]
    [ClientOnly]
    public void OpenChestIsLoggedOnceWhoeverOwnsIt()
    {
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        DiagnosticsPatch.Install();
        int Opens() => Logs(directory).Split('\n').Count(line => line.Contains("\topen-use\t"));

        Container remote = Chest(200);
        Container other = Chest(200);

        static void Frames(Container chest)
        {
            for (int frame = 0; frame < 5; frame++)
                chest.SetInUse(true);
        }

        Frames(remote);
        Assert.That(Opens(), Is.EqualTo(1), "one row for a chest someone else owns");
        remote.SetInUse(false);
        Frames(remote);
        Assert.That(Opens(), Is.EqualTo(2), "opened again");
        // The screen can switch chests without closing the first one
        Frames(other);
        Frames(remote);
        Assert.That(Opens(), Is.EqualTo(4), "switched there and back");
    }

    [Test]
    [ClientOnly]
    public void LostItemsAreFlaggedWhileYourOwnChestIsOpen()
    {
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        DiagnosticsPatch.Install();

        string Settled(Container chest)
        {
            Payload(chest, "wood", 10);
            load.Invoke(chest, null);
            player.GetInventory().GetAllItems().Clear();
            player.GetInventory().GetAllItems().Add(Item("wood", 10));
            chest.SetInUse(true);
            // The game's own use flag bumps the revision, and nothing reloads until the chest closes
            ChestZdo(chest).Set(ZDOVars.s_inUse, 1);
            ItemLedger.BeginOperation("DoQuickStack", player, [chest], []);
            player.GetInventory().GetAllItems().Clear();
            ItemLedger.EndOperation(player);
            now += 16;
            ItemLedger.Tick();
            return Logs(directory).Split('\n').Last(line => line.Contains("\toperation-settled\t"));
        }

        string own = Settled(Chest(100));
        Assert.That(own, Does.Contain("\tWarning\t").And.Not.Contain("unchecked_not_loaded"));
        string remote = Settled(Chest(200));
        Assert.That(remote, Does.Contain("\tInfo\t").And.Contain("unchecked_not_loaded=true"));
    }

    [Test]
    public void LockedOldLogDoesNotStopTheEventLog()
    {
        string directory = Sandbox("chest-logs");
        Directory.CreateDirectory(directory);
        string[] old = Enumerable
            .Range(0, 25)
            .Select(i =>
            {
                string path = Path.Combine(
                    directory,
                    "DiagLayer-events-client-20200101T000000-" + i.ToString("x12") + "-001.tsv"
                );
                File.WriteAllText(path, "#\n");
                File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1).AddMinutes(i));
                return path;
            })
            .ToArray();
        var log = new List<string>();
        using var scope = ScopedOverride.Logs(warning: log.Add, error: log.Add);

        using (new FileStream(old[2], FileMode.Open, FileAccess.Read, FileShare.None))
        {
            ChestDiagnostics.Configure(directory, false, 1L << 20);
            ChestDiagnostics.RecordText("after-cleanup", "still writing");
            ChestDiagnostics.Disable();
        }

        Assert.That(Directory.GetFiles(directory, "*.tsv").Count(path => !old.Contains(path)), Is.EqualTo(1));
        Assert.That(Logs(directory), Does.Contain("still writing"));
        Assert.That(old.Take(6).Where(File.Exists), Is.EqualTo(new[] { old[2] }), "the rest of the cleanup ran");
        Assert.That(log, Has.Count.EqualTo(1).And.Some.Contain("could not delete an old file"));
    }

    [Test]
    public void NewestPartsAreKeptPastPart999()
    {
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 1200L);
        FieldInfo part = AccessTools.Field(typeof(ChestDiagnostics), "part");
        part.SetValue(null, 980);
        for (int i = 0; i < 400 && (int)part.GetValue(null) < 1003; i++)
            ChestDiagnostics.RecordText("rotation-test", new string('x', 200));

        int[] parts = Directory
            .GetFiles(directory, "*.tsv")
            .Select(path => int.Parse(Path.GetFileNameWithoutExtension(path).Split('-').Last()))
            .OrderBy(number => number)
            .ToArray();
        Assert.That(parts, Is.EqualTo(new[] { 1 }.Concat(Enumerable.Range(988, 16))));
    }

    [Test]
    public void EveryConfigureStartsItsOwnEventLog()
    {
        string directory = Sandbox("chest-logs");
        var errors = new List<string>();
        using var scope = ScopedOverride.Logs(error: errors.Add);

        for (int i = 0; i < 2; i++)
        {
            ChestDiagnostics.Configure(directory, false, 1L << 20);
            ChestDiagnostics.Disable();
        }

        Assert.That(Directory.GetFiles(directory, "*.tsv"), Has.Length.EqualTo(2));
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void ReportShowsTheFirstFindingsAndTheNewest()
    {
        ChestDiagnostics.Configure(Sandbox("chest-logs"), false, 1L << 24);
        for (int i = 0; i < 100; i++)
            ChestDiagnostics.Record("finding", null, "number=" + i + ";", Severity.Problem);

        for (int i = 0; i < 35; i++)
            DiagnosticReport.Capture("OtherMod", LogLevel.Error, "problem " + i);

        string text = DiagnosticReport.Snapshot(false, null);
        int start = text.IndexOf("## Problems and warnings", StringComparison.Ordinal);
        string findings = text.Substring(
            start,
            text.IndexOf("## Errors and exceptions", StringComparison.Ordinal) - start
        );
        Assert.That(findings, Does.Match(@"Showing the first 10 and the newest 50 of \d+\."));

        // Findings from the tests before this one are still in the session, so go by position and not by count
        int[] shown = findings
            .Split('\n')
            .Where(line => line.StartsWith("> ", StringComparison.Ordinal))
            .Select(line =>
            {
                int at = line.IndexOf("| number=", StringComparison.Ordinal);
                return at < 0 ? -1 : int.Parse(line.Substring(at + 9).TrimEnd().TrimEnd(';'));
            })
            .ToArray();
        Assert.That(shown, Has.Length.EqualTo(60));
        Assert.That(shown.Take(10), Has.All.LessThan(10), "the session's first findings");
        Assert.That(shown.Skip(10), Is.EqualTo(Enumerable.Range(50, 50)), "then the newest");
        Assert.That(text, Does.Match(@"Showing the newest 30 of \d+\.").And.Contain("problem 34"));
    }

    [Test]
    [ClientOnly]
    public void QuickStackBurstsSettleAfterReturns()
    {
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        DiagnosticsPatch.Install();

        static void Changed() =>
            AccessTools.Method(typeof(Inventory), "Changed").Invoke(player.GetInventory(), [false, false]);

        Container remote = Chest(200);
        Payload(remote, "wood", 10);
        load.Invoke(remote, null);
        player.GetInventory().GetAllItems().Add(Item("wood", 15));

        Container[] first = ItemLedger.BeginOperation("DoQuickStack", player, [remote], []);

        player.GetInventory().GetAllItems().Clear();
        ItemLedger.EndOperation(player);

        Container[] second = ItemLedger.BeginOperation("DoQuickStack", player, [remote], []);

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
        Assert.That(first.Length == 1 && second.Length == 0, "chest joins once per burst");

        // Owner ghosts us: items left player inv and never landed in a chest
        ItemLedger.BeginOperation("DoQuickStack", player, [remote], []);
        player.GetInventory().GetAllItems().Clear();
        ItemLedger.EndOperation(player);
        now = 8;
        ItemLedger.Tick();
        string text = DiagnosticReport.Snapshot(false, null);
        Assert.That(
            text.Contains("WARNING operation-settled") && text.Contains("unaccounted=wood:q1:w0=-10"),
            "lost items flagged"
        );
        ChestDiagnostics.Mark("tester", "wood gone");
        text = DiagnosticReport.Snapshot(false, null);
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

    [Test]
    [ClientOnly]
    public void SettledBurstNamesNearestChestBeyondRange()
    {
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 1L << 20);

        Container Stocked()
        {
            Container chest = Chest(100);
            Payload(chest, "silverore", 5);
            load.Invoke(chest, null);
            return chest;
        }

        Container near = Stocked();
        Container far = Stocked();
        player.GetInventory().GetAllItems().Add(Item("silverore", 7));
        ItemLedger.BeginOperation("DoQuickStack", player, [], [(far, 80f), (near, 50f), (far, 80f)]);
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

    [Test]
    public void DiagnosticsCaptureOwnerLossArrivalsAndSaves()
    {
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 2400L);
        DiagnosticsPatch.Install();

        Container chest = Chest(100);
        ChestZdo(chest).SetOwner(200);
        Payload(chest, "wood", 10);
        load.Invoke(chest, null);
        string records = Logs(directory);
        Assert.That(
            records.Contains("inventory-refreshed")
                && records.Contains("wood:q1:w0=10")
                && records.Contains("from=100;to=200"),
            "actionable state records"
        );

        ZPackage arrival = Arrive(ChestZdo(chest), 4, ChestZdo(chest).DataRevision + 1, 300, Vector3.zero);
        Assert.That(
            arrival.GetPos() == 0
                && Logs(directory).Contains("incoming_owner=300")
                && Logs(directory).Contains("applies_data=True"),
            "arrival evidence"
        );

        AccessTools.Method(typeof(Container), "Save").Invoke(chest, null);
        ChestDiagnostics.Mark("tester", "chest showed old items");

        for (int i = 0; i < 2; i++)
            DiagnosticReport.Capture("OtherMod", LogLevel.Error, "NullReferenceException: boom\n  at Other.Method ()");

        DiagnosticReport.Capture("DiagLayer", LogLevel.Info, "DiagLayer: APPLIED; fixture");
        DiagnosticReport.Capture("DeepNorthCompat", LogLevel.Info, "Chests: APPLIED; fixture");
        var hello = new ZPackage();
        hello.Write(Encoding.UTF8.GetBytes("Chests"));
        hello.Write(true);
        Call(typeof(DiagnosticReport), "ReceiveHello", null, new ZPackage(hello.GetArray()));

        string text = DiagnosticReport.Snapshot(false, null);
        string finding = text.Substring(text.IndexOf("### PROBLEM NON_OWNER_WRITE", StringComparison.Ordinal));
        finding = finding.Substring(0, finding.IndexOf("\n## ", StringComparison.Ordinal));
        Assert.That(
            finding.Contains("stack: Container.DMD<Container::Save>") && finding.Contains("from=100;to=200"),
            "non-owner save with its caller and chest history: " + finding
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
        Assert.That(files.Select(file => file.Name.Split('-')[4]).Distinct().Count() == 20, "twenty sessions retained");
        Assert.That(
            Array.Exists(files, file => file.Name.Contains("-000000000018-"))
                && !Array.Exists(files, file => file.Name.Contains("-000000000000-")),
            "newest sessions retained"
        );
        Assert.That(
            current.Length == 17
                && Array.Exists(current, file => file.Name.EndsWith("-001.tsv"))
                && files.All(file => file.Length <= 2400),
            "parts bounded, start kept"
        );

        ChestDiagnostics.Configure(directory, true, 2400L);
        ChestDiagnostics.Close();
        Assert.That(Directory.GetFiles(directory, "*server*.tsv").Length == 1, "server directory role");
        ChestDiagnostics.Disable();
    }

    [Test]
    public void FailedLoadKeepsTheGamesExceptionAndLaterChangesAreRecorded()
    {
        string directory = Sandbox("chest-logs");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        DiagnosticsPatch.Install();
        Container chest = Chest(100);
        ChestZdo(chest).Set(ZDOVars.s_items, [1]);

        Exception? thrown = Assert.Throws<TargetInvocationException>(() => load.Invoke(chest, null))?.InnerException;
        Assert.That(
            thrown is EndOfStreamException && thrown.StackTrace.Contains("Inventory.Load"),
            "the game's own exception and stack: " + thrown
        );

        chest.GetInventory().GetAllItems().Add(Item("wood", 3));
        AccessTools.Method(typeof(Inventory), "Changed").Invoke(chest.GetInventory(), [false, false]);
        Assert.That(
            Logs(directory).Contains("\tinventory-changed\t") && Logs(directory).Contains("wood:q1:w0=3"),
            "change after the failed load"
        );
    }

    private static void WriteRecord(
        ZPackage packet,
        ZDO zdo,
        ushort ownerRevision,
        uint revision,
        long owner,
        Vector3 position,
        int size
    )
    {
        packet.Write(zdo.m_uid);
        packet.Write(ownerRevision);
        packet.Write(revision);
        packet.Write(owner);
        packet.Write(position);
        packet.Write(size);
    }

    private static ZPackage Arrive(ZDO zdo, ushort ownerRevision, uint revision, long owner, Vector3 position)
    {
        var packet = new ZPackage();
        packet.Write(0);
        WriteRecord(packet, zdo, ownerRevision, revision, owner, position, 0);
        packet.Write(ZDOID.None);
        var arrival = new ZPackage(packet.GetArray());
        Call(typeof(DiagnosticsPatch), "Received", null, arrival);
        return arrival;
    }

    private static void SetView(Type type, object target, ZNetView view) =>
        AccessTools.Field(type, "m_nview").SetValue(target, view);

    private static ZNetView View(long owner)
    {
        ZNetView view = Fake<ZNetView>();
        var zdo = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO));
        zdo.m_uid = new ZDOID(100, NextId());
        zdo.SetOwner(owner);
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
        Container chest = Fake<Container>();
        SetView(typeof(Container), chest, View(owner));
        AccessTools.Field(typeof(Container), "m_inventory").SetValue(chest, new Inventory("chest", null, 5, 3));
        AccessTools.Field(typeof(Container), "m_height").SetValue(chest, 3);
        AccessTools.Field(typeof(Container), "m_lastRevision").SetValue(chest, uint.MaxValue);
        chest.m_openEffects = new EffectList();
        ContainerTracker.Track(chest);
        return chest;
    }

    private static ItemDrop.ItemData Item(string name, int amount)
    {
        ItemDrop.ItemData item = Fakes.Item(name, amount);
        item.m_dropPrefab = Fake<GameObject>();
        names[item.m_dropPrefab] = name;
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

    private static bool Skip() => false;

    private static void CountId()
    {
        if (--idsLeft <= 0)
            throw new InvalidOperationException("too many IDs read");
    }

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

    private static bool TimeNow(ref float __result)
    {
        __result = now;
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
