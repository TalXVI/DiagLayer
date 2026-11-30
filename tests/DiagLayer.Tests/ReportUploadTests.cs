using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using DiagLayer;
using HarmonyLib;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class ReportUploadTests
{
    private static readonly List<(string Method, ZPackage Package)> acks = [];
    private static uint id = 95000;
    private UploadLab lab = null!;
    private ScopedOverride? accept;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        lab = new UploadLab();
        accept = ScopedOverride.ReportAccept(true);
        lab.Open();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        try
        {
            ChestDiagnostics.Disable();
            ChestDiagnostics.Clear();
            DiagnosticReport.Clear();
            lab.fixture.UnpatchSelf();
            DiagnosticsPatch.Reset();
            ContainerTracker.Reset();
            lab.net.SetValue(null, lab.previousNet);
        }
        finally
        {
            accept?.Dispose();
            accept = null;
        }
    }

    [Test]
    public void ServerSavesReportUnderConnectionIdentity() => lab.ServerSavesReportUnderConnectionIdentity();

    [Test]
    public void RefusesUnsafeOrUnidentifiedUploads() => lab.RefusesUnsafeOrUnidentifiedUploads();

    [Test]
    public void RefusesCorruptGzip() => lab.RefusesCorruptGzip();

    [Test]
    public void RetentionKeepsNewestReportsAndIndexLines() => lab.RetentionKeepsNewestReportsAndIndexLines();

    [Test]
    public void RedactionRemovesUserFoldersAndAddresses() => UploadLab.RedactionRemovesUserFoldersAndAddresses();

    [Test]
    public void PreviousSessionReportSurvivesRestart() => lab.PreviousSessionReportSurvivesRestart();

    [Test]
    public void VerifyingAgainLeavesStatusAndUploads() => UploadLab.VerifyingAgainLeavesStatusAndUploads();

    private sealed class UploadLab
    {
        internal readonly Harmony fixture;
        internal readonly FieldInfo net;
        internal readonly object? previousNet;
        internal readonly string directory;
        internal readonly string submissions;
        internal readonly ZNet server;
        internal readonly List<ZNetPeer> peers;
        internal readonly ZNetPeer peer;

        internal UploadLab()
        {
            fixture = new Harmony("DiagLayer.Tests.ReportUpload");
            net = AccessTools.Field(typeof(ZNet), "m_instance");
            previousNet = net.GetValue(null);
            directory = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "sandbox",
                "upload-" + Guid.NewGuid().ToString("N")
            );
            submissions = Path.Combine(directory, "submissions");
            server = Fake<ZNet>();
            peers = [];
            AccessTools.Field(typeof(ZNet), "m_peers").SetValue(server, peers);
            peer = Peer(7, "Talent");
        }

        internal void Open()
        {
            Hook(fixture, typeof(ZNet), "IsServer", nameof(True));
            Hook(fixture, typeof(ZRpc), "Invoke", nameof(Invoked), [typeof(string), typeof(object[])]);
            Hook(fixture, typeof(ZSteamSocket), "GetHostName", nameof(HostName));
            Hook(fixture, typeof(SystemInfo), "get_operatingSystem", nameof(OperatingSystem));
            net.SetValue(null, server);
            peers.Add(peer);
            ChestDiagnostics.Configure(directory, true, 1L << 20);
            DiagnosticsPatch.Reset();
            DiagnosticsPatch.Install();
            DiagnosticsPatch.Verify();
            Assert.That(DiagnosticsPatch.Enabled, "diagnostics hooks enabled");
        }

        internal static void VerifyingAgainLeavesStatusAndUploads()
        {
            var logs = new List<string>();
            using var scope = LogScope.Capture(info: logs.Add, error: logs.Add);
            DiagnosticsPatch.Verify();
            DiagnosticsPatch.Verify();
            Assert.That(
                logs.Count == 0 && DiagnosticsPatch.Enabled && ReportUpload.Accepting,
                "no new status line; uploads still accepted"
            );
        }

        internal void ServerSavesReportUnderConnectionIdentity()
        {
            Reset();

            ZPackage ack = Send(
                peer,
                Packet(41, "marker", "chest showed old items", "Mallory", "# client report\nclient line")
            )!;

            Assert.That(ack.ReadLong() == 41 && ack.ReadBool(), "saved");
            string reference = Text(ack);
            string file = Directory.GetFiles(submissions, "*.md").Single();
            Assert.That(
                Path.GetFileName(file)
                    .StartsWith(reference.Split('-')[0] + "-Talent-76561198000000001-", StringComparison.Ordinal),
                "file name: " + file
            );
            string saved = File.ReadAllText(file);
            Assert.That(
                saved.Contains("- Reporter: Talent (platform ID 76561198000000001, peer 7)"),
                "identity from the connection"
            );
            Assert.That(
                saved.Contains("- Client claims: Mallory (player ID 99). This differs"),
                "claimed identity shown apart"
            );
            Assert.That(
                saved.Contains("- Note: chest showed old items")
                    && saved.Contains("client line")
                    && saved.Contains("# Server report at receipt"),
                "note, client and server reports"
            );
            string[] index = File.ReadAllLines(Path.Combine(submissions, "index.tsv"));
            Assert.That(
                index.Length == 2
                    && index[1].Contains(reference)
                    && index[1].Contains("\tTalent\t76561198000000001\t")
                    && index[1].EndsWith("chest showed old items"),
                "index line"
            );
            Assert.That(
                DiagnosticReport.Build(false).Contains("Talent (peer 7): chest showed old items"),
                "accepted marker upload recorded on server"
            );
        }

        internal void RefusesUnsafeOrUnidentifiedUploads()
        {
            Reset();
            Assert.That(Compress(new string('x', 600 * 1024)) == null, "over the text limit");
            (byte[] body, int length) = Compress("expands past what it declares")!.Value;
            ZPackage ack = Send(peer, Pack(42, "report", "", "Talent", body, length - 5))!;
            Assert.That(
                ack.ReadLong() == 42 && !ack.ReadBool() && Text(ack).Contains("longer than declared"),
                "expansion refused"
            );
            var forged = new ZPackage();
            forged.Write(1);
            forged.Write(43L);
            forged.Write(int.MaxValue);
            ack = Send(peer, forged)!;
            Assert.That(
                ack.ReadLong() == 43 && !ack.ReadBool() && Text(ack).Contains("field length"),
                "oversized field refused"
            );
            Assert.That(
                Send(Peer(8, "Stranger"), Packet(44, "report", "", "Stranger", "text")) == null,
                "unknown connection gets no answer"
            );
            Assert.That(
                !Directory.Exists(submissions) || Directory.GetFiles(submissions, "*.md").Length == 0,
                "nothing saved"
            );
            Send(peer, Packet(45, "report", "", "Talent", "text"));
            ack = Send(peer, Packet(46, "report", "", "Talent", "text"))!;
            Assert.That(
                ack.ReadLong() == 46 && !ack.ReadBool() && Text(ack).Contains("too many reports"),
                "rate limited after a burst"
            );
        }

        internal void RefusesCorruptGzip()
        {
            Reset();
            ZPackage ack = Send(peer, Pack(47, "report", "", "Talent", [0xff, 0xff, 0xff, 0xff], 4))!;
            Assert.That(
                ack.ReadLong() == 47 && !ack.ReadBool() && Text(ack).Contains("malformed"),
                "malformed report acknowledged"
            );
        }

        internal void RetentionKeepsNewestReportsAndIndexLines()
        {
            Reset();
            Directory.CreateDirectory(submissions);

            string Name(DateTime at, string player) => at.ToString("yyyyMMddTHHmmssfff") + "-" + player + "-1-abcd.md";

            var lines = new List<string> { "received_utc\treference\tkind\tplayer\tplatform_id\tpeer\tfile\tnote" };

            void Add(string name)
            {
                File.WriteAllText(Path.Combine(submissions, name), "x");
                lines.Add("t\tr\treport\tp\th\t1\t" + name + "\tn");
            }

            DateTime now = DateTime.UtcNow;
            for (int i = 0; i < 25; i++)
                Add(Name(now.AddMinutes(-i), "A").Replace("-1-", "-111-"));

            Add(Name(now, "B").Replace("-1-", "-222-"));
            Add(Name(now.AddDays(-31), "B").Replace("-1-", "-222-"));
            File.WriteAllLines(Path.Combine(submissions, "index.tsv"), lines);
            File.WriteAllText(Path.Combine(submissions, "crashed.md.tmp"), "x");
            ReportUpload.Prune(submissions);
            string[] kept = Directory.GetFiles(submissions, "*.md").Select(Path.GetFileName).ToArray()!;
            Assert.That(kept.Count(name => name.Contains("-111-")) == 20, "per-player cap");
            Assert.That(kept.Count(name => name.Contains("-222-")) == 1, "age limit");
            Assert.That(!File.Exists(Path.Combine(submissions, "crashed.md.tmp")), "temporary file removed");
            string[] index = File.ReadAllLines(Path.Combine(submissions, "index.tsv"));
            Assert.That(
                index.Length == 22 && index.Skip(1).All(line => kept.Contains(line.Split('\t')[6])),
                "index matches the kept files"
            );
        }

        internal static void RedactionRemovesUserFoldersAndAddresses()
        {
            string text = ReportUpload.Redact(
                "at C:\\Users\\alice\\AppData\\Roaming\\mod.dll; /home/bob/.config/x; connect 203.0.113.5:2456, host 203.0.113.0, lan 192.168.1.20. Then 10.0.0.7; build 1.0.20.3.1; "
                    + "server 5.9.12.4:2456; host 5.9.12.4; server 5.9.12.5; plugin Network 1.1.0.0; mscorlib, Version=4.0.0.0; version=1.3.16.2; 12:34:56.789; 00:42:27: line; "
                    + "fe80::1ff:fe23:4567:890a; fdab::beef; loopback ::1; ::ffff:198.51.100.7; Bed::Interact"
            );

            Assert.That(!text.Contains("alice") && !text.Contains("bob"), "user names: " + text);

            bool v4 =
                !text.Contains("203.0.113.5")
                && !text.Contains("203.0.113.0")
                && !text.Contains("192.168.1.20")
                && !text.Contains("5.9.12.4")
                && !text.Contains("5.9.12.5")
                && !text.Contains("10.0.0.7");

            bool v6 =
                !text.Contains("fe80") && !text.Contains("fdab") && !text.Contains("::1") && !text.Contains("198.51");

            Assert.That(v4 && v6, "addresses: " + text);

            bool versions =
                text.Contains("Network 1.1.0.0")
                && text.Contains("build 1.0.20.3.1")
                && text.Contains("Version=4.0.0.0")
                && text.Contains("version=1.3.16.2");

            bool names =
                text.Contains("12:34:56.789") && text.Contains("00:42:27: line") && text.Contains("Bed::Interact");

            Assert.That(versions && names, "versions, times and names kept: " + text);
        }

        internal void PreviousSessionReportSurvivesRestart()
        {
            ChestDiagnostics.Configure(directory, false, 1L << 20);
            Call(typeof(DiagnosticReport), "SaveLatest", false);
            DiagnosticReport.PreservePrevious();
            string reports = Path.Combine(directory, "reports");
            Assert.That(!File.Exists(Path.Combine(reports, "DiagLayer-report-client-latest.md")), "latest moved aside");
            (string Path, string Text, long World, bool Clean, bool Sent)? previous = Previous();
            Assert.That(previous != null && !previous.Value.Clean && !previous.Value.Sent, "unclean and unsent");
            DiagnosticReport.MarkPreviousSent(previous!.Value.Path);
            Assert.That(Previous()?.Sent == true, "marked sent");
            DiagnosticReport.WorldShutdown();
            DiagnosticReport.PreservePrevious();
            Assert.That(Previous()?.Clean == true, "a shutdown is clean");
            ChestDiagnostics.Configure(directory, true, 1L << 20);
        }
    }

    private static void Reset()
    {
        ReportUpload.Clear();
        string? submissions = ReportUpload.Directory();
        if (submissions != null && Directory.Exists(submissions))
            Directory.Delete(submissions, true);
    }

    private static ZPackage Packet(long request, string kind, string note, string name, string text)
    {
        (byte[] body, int length) = Compress(text)!.Value;
        return Pack(request, kind, note, name, body, length);
    }

    private static ZPackage Pack(long request, string kind, string note, string name, byte[] body, int length) =>
        ReportUpload.Pack(request, kind, note, name, 99L, DateTime.UtcNow, null, ZDOID.None, body, length);

    private static (byte[] Body, int Length)? Compress(string text) => ReportUpload.Compress(text);

    private static ZPackage? Send(ZNetPeer from, ZPackage package)
    {
        acks.Clear();
        Call(typeof(ReportUpload), "Receive", from.m_rpc, new ZPackage(package.GetArray()));

        if (acks.Count == 0)
            return null;

        Assert.That(acks.Single().Method == "DiagLayer.ReportAck.v1", "acknowledgement name");
        var ack = new ZPackage(acks[0].Package.GetArray());
        Assert.That(ack.ReadInt() == 1, "acknowledgement format");
        return ack;
    }

    private static (string Path, string Text, long World, bool Clean, bool Sent)? Previous() =>
        DiagnosticReport.Previous();

    private static string Text(ZPackage package) => Encoding.UTF8.GetString(package.ReadByteArray());

    private static ZNetPeer Peer(long uid, string name)
    {
        var peer = (ZNetPeer)FormatterServices.GetUninitializedObject(typeof(ZNetPeer));
        peer.m_uid = uid;
        peer.m_playerName = name;
        peer.m_rpc = (ZRpc)FormatterServices.GetUninitializedObject(typeof(ZRpc));
        peer.m_socket = (ZSteamSocket)FormatterServices.GetUninitializedObject(typeof(ZSteamSocket));
        return peer;
    }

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
            prefix: new HarmonyMethod(AccessTools.Method(typeof(ReportUploadTests), prefix))
        );

    private static bool True(ref bool __result)
    {
        __result = true;
        return false;
    }

    private static bool Invoked(string __0, object[] __1)
    {
        acks.Add((__0, (ZPackage)__1[0]));
        return false;
    }

    private static bool HostName(ref string __result)
    {
        __result = "76561198000000001";
        return false;
    }

    private static bool OperatingSystem(ref string __result)
    {
        __result = "fixture";
        return false;
    }
}
