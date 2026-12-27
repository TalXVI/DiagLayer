using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using BepInEx;
using DiagLayer;
using HarmonyLib;
using NUnit.Framework;
using UnityEngine;
using static Fakes;

[TestFixture]
public sealed class ReportUploadTests
{
    private const string PlatformId = "76561198000000001";
    private static readonly List<(string Method, ZPackage Package)> sent = [];
    private static readonly List<string> printed = [];
    private static bool isServer;
    private readonly List<ZNetPeer> peers = [];
    private Harmony fixture = null!;
    private ZNetPeer peer = null!;
    private string directory = null!;
    private string submissions = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        fixture = new Harmony("DiagLayer.Tests.ReportUpload");
        Hook(fixture, typeof(ZNet), "IsServer", IsServer);
        Hook(fixture, typeof(ZRpc), "Invoke", Invoked, [typeof(string), typeof(object[])]);
        Hook(fixture, typeof(ZSteamSocket), "GetHostName", HostName);
        Hook(fixture, typeof(Terminal), "AddString", Printed, [typeof(string)]);
        Hook(fixture, typeof(SystemInfo), "get_operatingSystem", Fakes.OperatingSystem);
        ZNet net = Fake<ZNet>();
        AccessTools.Field(typeof(ZNet), "m_peers").SetValue(net, peers);
        AccessTools.Field(typeof(ZNet), "m_instance").SetValue(null, net);
        var objects = (ZDOMan)FormatterServices.GetUninitializedObject(typeof(ZDOMan));
        AccessTools.Field(typeof(ZDOMan), "m_objectsByID").SetValue(objects, new Dictionary<ZDOID, ZDO>());
        AccessTools.Field(typeof(ZDOMan), "s_instance").SetValue(null, objects);
        DiagnosticsPatch.Install();
        DiagnosticsPatch.Verify();
        Assert.That(DiagnosticsPatch.Enabled, "diagnostics hooks enabled");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        ResetDiagnostics();
        fixture.UnpatchSelf();
        AccessTools.Field(typeof(ZNet), "m_connectionStatus").SetValue(null, ZNet.ConnectionStatus.None);
        AccessTools.Field(typeof(ZNet), "m_instance").SetValue(null, null);
        AccessTools.Field(typeof(ZDOMan), "s_instance").SetValue(null, null);
    }

    [SetUp]
    public void SetUp()
    {
        directory = Sandbox("upload");
        submissions = Path.Combine(directory, "submissions");
        ChestDiagnostics.Configure(directory, true, 1L << 20);
        ReportUpload.Clear();
        isServer = true;
        peer = Peer(7, "Talent");
        peers.Clear();
        peers.Add(peer);
        sent.Clear();
        printed.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        ChestDiagnostics.Disable();
        Directory.Delete(directory, true);
    }

    [Test]
    public void ServerSavesReportUnderConnectionIdentity()
    {
        ZPackage ack = Send(
            peer,
            Packet(41, "marker", "chest showed old items", "Mallory", "# client report\nclient line")
        )!;

        Assert.That(ack.ReadLong() == 41 && ack.ReadBool(), "saved");
        string reference = Text(ack);
        string file = Directory.GetFiles(submissions, "*.md").Single();
        Assert.That(
            Path.GetFileName(file)
                .StartsWith(reference.Split('-')[0] + "-Talent-" + PlatformId + "-", StringComparison.Ordinal),
            "file name: " + file
        );
        string saved = File.ReadAllText(file);
        Assert.That(
            saved.Contains("- Reporter: Talent (platform ID " + PlatformId + ", peer 7)"),
            "identity from the connection"
        );
        Assert.That(
            saved.Contains("- Client claims: Mallory (player ID 99). This differs"),
            "claimed identity shown apart"
        );
        Assert.That(
            saved.Contains("- Note: chest showed old items")
                && saved.Contains("client line")
                && saved.Contains("# DiagLayer diagnostic report (server)"),
            "note, client and server reports"
        );
        string[] index = File.ReadAllLines(Path.Combine(submissions, "index.tsv"));
        Assert.That(
            index.Length == 2
                && index[1].Contains(reference)
                && index[1].Contains("\tTalent\t" + PlatformId + "\t")
                && index[1].EndsWith("chest showed old items"),
            "index line"
        );
        Assert.That(
            DiagnosticReport.Snapshot(false, null).Contains("Talent (peer 7): chest showed old items"),
            "accepted marker upload recorded on server"
        );
    }

    // Written out by hand because older clients keep sending exactly this
    [Test]
    public void ServerReadsTheReleasedPacketLayout([Values] bool aimed)
    {
        (byte[] body, int length) = ReportUpload.Compress("client line")!.Value;
        var packet = new ZPackage();
        packet.Write(1);
        packet.Write(48L);
        packet.Write(Encoding.UTF8.GetBytes("report"));
        packet.Write(Encoding.UTF8.GetBytes("a note"));
        packet.Write(Encoding.UTF8.GetBytes("Mallory"));
        packet.Write(99L);
        packet.Write(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).Ticks);
        packet.Write(aimed);
        if (aimed)
        {
            packet.Write(new Vector3(12, 34, -56));
            packet.Write(new ZDOID(3, 4));
        }

        packet.Write(length);
        packet.Write(body);

        ZPackage ack = Send(peer, packet)!;
        Assert.That(ack.ReadLong() == 48 && ack.ReadBool(), "saved");
        string saved = File.ReadAllText(Directory.GetFiles(submissions, "*.md").Single());
        Assert.That(
            saved.Contains("- Note: a note")
                && saved.Contains("- Client claims: Mallory (player ID 99)")
                && saved.Contains("- Kind: report")
                && saved.Contains("Client clock 2026-01-02 03:04:05 UTC")
                && saved.Contains("client line"),
            saved
        );
        Assert.That(
            saved.Contains("position: (12, 34, -56)") == aimed
                && saved.Contains("looked-at creature id=3:4: unknown to this peer") == aimed,
            "world probe at the client's position: " + saved
        );
    }

    [Test]
    public void ServerSavesNothingWhenAcceptIsOff()
    {
        using var accept = ScopedOverride.ReportAccept(false);
        Assert.That(Send(peer, Packet(49, "report", "", "Talent", "text")) == null, "no answer");
        Assert.That(!Directory.Exists(submissions), "nothing saved");
    }

    [Test]
    public void RefusesUnsafeOrUnidentifiedUploads()
    {
        (byte[] body, int length) = ReportUpload.Compress("expands past what it declares")!.Value;

        string Refusal(ZPackage package)
        {
            ReportUpload.Clear();
            ZPackage ack = Send(peer, package)!;
            Assert.That(ack.ReadLong() == 42 && !ack.ReadBool(), "refused");
            return Text(ack);
        }

        ZPackage Forged(int size)
        {
            var package = new ZPackage();
            package.Write(1);
            package.Write(42L);
            package.Write(size);
            return package;
        }

        Assert.That(
            Refusal(Pack(42, "report", "", "Talent", body, length - 5)),
            Does.Contain("longer than declared"),
            "expansion"
        );
        Assert.That(
            Refusal(Pack(42, "report", "", "Talent", body, 512 * 1024 + 1)),
            Does.Contain("declared size"),
            "declared more than the text limit"
        );
        Assert.That(Refusal(Forged(int.MaxValue)), Does.Contain("field length"), "oversized field");
        Assert.That(Refusal(Forged(10)), Does.Contain("field length"), "field past the end of the packet");
        Assert.That(
            Refusal(Pack(42, new string('x', 17), "", "Talent", body, length)),
            Does.Contain("field length"),
            "field over its own limit"
        );
        Assert.That(
            Refusal(Pack(42, "report", "", "Talent", new byte[64 * 1024 + 1], length)),
            Does.Contain("field length"),
            "body over the compressed limit"
        );
        Assert.That(
            Send(Peer(8, "Stranger"), Packet(44, "report", "", "Stranger", "text")) == null,
            "unknown connection gets no answer"
        );
        Assert.That(!Directory.Exists(submissions), "nothing saved");
    }

    [Test]
    public void ClientCompressesOnlyWhatTheServerAccepts()
    {
        Assert.That(ReportUpload.Compress(new string('x', 512 * 1024)) != null, "at the text limit");
        Assert.That(ReportUpload.Compress(new string('x', 512 * 1024 + 1)) == null, "over the text limit");
        byte[] noise = new byte[100 * 1024];
        new System.Random(1).NextBytes(noise);
        Assert.That(ReportUpload.Compress(Convert.ToBase64String(noise)) == null, "over the compressed limit");
    }

    [Test]
    public void EachPeerGetsItsOwnBurstOfThree()
    {
        ZNetPeer other = Peer(8, "Other");
        peers.Add(other);
        (byte[] body, int length) = ReportUpload.Compress("text")!.Value;

        for (int i = 0; i < 2; i++)
            Send(peer, Pack(43, "report", "", "Talent", body, length - 1));

        ZPackage ack = Send(peer, Packet(45, "report", "", "Talent", "text"))!;
        Assert.That(ack.ReadLong() == 45 && ack.ReadBool(), "third upload saved");
        ack = Send(peer, Packet(46, "report", "", "Talent", "text"))!;
        Assert.That(
            ack.ReadLong() == 46 && !ack.ReadBool() && Text(ack).Contains("too many reports"),
            "rate limited after a burst"
        );
        ack = Send(other, Packet(47, "report", "", "Other", "text"))!;
        Assert.That(ack.ReadLong() == 47 && ack.ReadBool(), "other peer not limited");
    }

    [Test]
    public void RefusesCorruptGzip()
    {
        ZPackage ack = Send(peer, Pack(47, "report", "", "Talent", [0xff, 0xff, 0xff, 0xff], 4))!;
        Assert.That(
            ack.ReadLong() == 47 && !ack.ReadBool() && Text(ack).Contains("malformed"),
            "malformed report acknowledged"
        );
    }

    [Test]
    public void ClientSendsOnlyRedactedTextToAServerThatCollectsReports()
    {
        const string Private = "C:\\Users\\alice\\mod.dll at 203.0.113.5";
        Terminal terminal = Client();

        ReportUpload.ServerAccepts = false;
        Submit(terminal, Private);
        Assert.That(sent.Count == 0 && printed.Single().Contains("doesn't collect reports"), "server does not collect");

        ReportUpload.ServerAccepts = true;
        using (ScopedOverride.ReportSend(false))
            Submit(terminal, Private);
        Assert.That(sent.Count == 0, "sending turned off");

        Submit(terminal, Private);
        Assert.That(sent.Single().Method == "DiagLayer.ReportUpload.v1", "upload name");
        var packet = new ZPackage(sent[0].Package.GetArray());
        packet.ReadInt();
        packet.ReadLong();
        Assert.That(Text(packet) == "report", "kind");
        string note = Text(packet);
        Text(packet);
        packet.ReadLong();
        packet.ReadLong();
        packet.ReadBool();
        packet.ReadInt();
        using var zip = new StreamReader(
            new GZipStream(new MemoryStream(packet.ReadByteArray()), CompressionMode.Decompress)
        );
        const string Redacted = "C:\\Users\\<user>\\mod.dll at <address>";
        Assert.That(note == Redacted, "note: " + note);
        Assert.That(zip.ReadToEnd() == "report " + Redacted, "report text");
    }

    [Test]
    public void AcknowledgementSettlesOnlyItsOwnUpload()
    {
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        Call(typeof(DiagnosticReport), "SaveLatest", false);
        DiagnosticReport.PreservePrevious();
        Terminal terminal = Client();
        ReportUpload.ServerAccepts = true;
        Submit(terminal, "", previous: true);

        long SentId()
        {
            var upload = new ZPackage(sent.Last().Package.GetArray());
            upload.ReadInt();
            return upload.ReadLong();
        }

        void Acknowledge(long request, bool saved)
        {
            var ack = new ZPackage();
            ack.Write(1);
            ack.Write(request);
            ack.Write(saved);
            ack.Write(Encoding.UTF8.GetBytes("reference-1"));
            printed.Clear();
            Call(typeof(ReportUpload), "ReceiveAck", peer.m_rpc, new ZPackage(ack.GetArray()));
        }

        Acknowledge(SentId() + 1, true);
        Submit(terminal, "");
        Assert.That(
            sent.Count == 1 && printed.Single().Contains("hasn't confirmed the previous report"),
            "still waiting for its own answer"
        );
        Assert.That(DiagnosticReport.Previous()?.Sent == false, "not marked sent by another answer");

        Acknowledge(SentId(), false);
        Assert.That(DiagnosticReport.Previous()?.Sent == false, "not marked sent by a refusal");
        Submit(terminal, "");
        Acknowledge(SentId(), true);
        Assert.That(DiagnosticReport.Previous()?.Sent == false, "not marked sent by a normal report");

        Submit(terminal, "", previous: true);
        Acknowledge(SentId(), true);
        Assert.That(printed.Single().Contains("Reference: reference-1"), "reference shown");
        Assert.That(DiagnosticReport.Previous()?.Sent == true, "marked sent");
        Submit(terminal, "");
        Assert.That(sent.Count == 4, "next report can go");
    }

    [Test]
    public void RetentionKeepsNewestReportsAndIndexLines()
    {
        Directory.CreateDirectory(submissions);

        string Name(DateTime at, string player, string platform) =>
            at.ToString("yyyyMMddTHHmmssfff") + "-" + player + "-" + platform + "-abcd.md";

        var lines = new List<string> { "received_utc\treference\tkind\tplayer\tplatform_id\tpeer\tfile\tnote" };

        void Add(string name)
        {
            File.WriteAllText(Path.Combine(submissions, name), "x");
            lines.Add("t\tr\treport\tp\th\t1\t" + name + "\tn");
        }

        DateTime now = DateTime.UtcNow;
        for (int i = 0; i < 25; i++)
            Add(Name(now.AddMinutes(-i), "A", "111"));

        Add(Name(now, "B", "222"));
        Add(Name(now.AddDays(-31), "B", "222"));
        File.WriteAllLines(Path.Combine(submissions, "index.tsv"), lines);
        string crashed = Path.Combine(submissions, Name(now, "C", "333") + ".tmp");
        string stray = Path.Combine(submissions, "notes.md.tmp");
        File.WriteAllText(crashed, "x");
        File.WriteAllText(stray, "x");

        // Not ours: a plain file, a bad suffix (not hex, too short), one part too many, a stamp that isn't a time
        string[] unrelated =
        [
            "notes.md",
            "20250101T000000000-A-333-zzzz.md",
            "20250101T000000000-A-333-abc.md",
            "20250101T000000000-A-333-abcd-copy.md",
            "20251301T000000000-A-333-abcd.md",
        ];
        foreach (string name in unrelated)
            File.WriteAllText(Path.Combine(submissions, name), "x");

        ReportUpload.Prune(submissions);
        string[] kept = Directory.GetFiles(submissions, "*.md").Select(Path.GetFileName).ToArray()!;
        Assert.That(kept.Count(name => name.Contains("-111-")) == 20, "per-player cap");
        Assert.That(
            kept.Contains(Name(now, "A", "111")) && !kept.Contains(Name(now.AddMinutes(-24), "A", "111")),
            "newest kept"
        );
        Assert.That(kept.Count(name => name.Contains("-222-")) == 1, "age limit");
        Assert.That(!File.Exists(crashed), "temporary file removed");
        Assert.That(File.Exists(stray), "somebody else's file left alone");
        Assert.That(unrelated.All(kept.Contains), "unrelated files kept: " + string.Join(", ", kept));
        string[] index = File.ReadAllLines(Path.Combine(submissions, "index.tsv"));
        Assert.That(
            index.Length == 22 && index.Skip(1).All(line => kept.Contains(line.Split('\t')[6])),
            "index matches the kept files"
        );
    }

    [Test]
    public void ExpiredReportsGoWithoutANewUpload()
    {
        string old = Expired("A");
        // Turning uploads off doesn't make the old ones any less expired
        using var off = ScopedOverride.ReportAccept(false);
        AccessTools.Field(typeof(ReportUpload), "nextPrune").SetValue(null, DateTime.MinValue);
        ReportUpload.Tick();
        Assert.That(!File.Exists(old), "expired report removed");
    }

    [Test]
    public void OneLockedReportDoesNotStopRetention()
    {
        string locked = Expired("A");
        string other = Expired("B");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            ReportUpload.Prune(submissions);

        Assert.That(!File.Exists(other), "the other expired report still goes");
        string index = File.ReadAllText(Path.Combine(submissions, "index.tsv"));
        Assert.That(index.Contains("-A-") && !index.Contains("-B-"), "index lists what is still there: " + index);
    }

    [Test]
    public void ReportCountsAsSavedWhenOnlyTheIndexFails()
    {
        Directory.CreateDirectory(Path.Combine(submissions, "index.tsv"));
        ZPackage ack = Send(peer, Packet(48, "report", "", "Talent", "text"))!;
        Assert.That(ack.ReadLong() == 48 && ack.ReadBool(), "player told it was saved");
        Assert.That(Directory.GetFiles(submissions, "*.md").Length == 1, "and it was");
    }

    [Test]
    public void SavingSwapsTheFileInsteadOfOverwritingIt()
    {
        string path = Save("first", "latest");
        // Whoever still has the old file open keeps the old file. Overwriting it in place would cut it short.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.That(Save("second", "latest"), Is.EqualTo(path));
        using var reader = new StreamReader(stream);
        Assert.That(reader.ReadToEnd(), Is.EqualTo("first"));
        Assert.That(File.ReadAllText(path), Is.EqualTo("second"));
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"), Is.Empty);
    }

    [Test]
    public void ReportsSavedInTheSameSecondKeepTheirOwnFiles()
    {
        string first = Save("first", "combined");
        string second = Save("second", "combined");
        Assert.That(first, Does.EndWith("-combined.md"));
        Assert.That(File.ReadAllText(first) + File.ReadAllText(second), Is.EqualTo("firstsecond"));
    }

    [TestCase(@"at C:\Users\John Smith\AppData\x.dll", @"at C:\Users\<user>\AppData\x.dll")]
    [TestCase(@"open ""C:\Users\John Smith"" failed", @"open ""C:\Users\<user>"" failed")]
    [TestCase(@"C:\Users\Dan O'Brien\x and D:/y", @"C:\Users\<user>\x and D:/y")]
    [TestCase(@"C:\\Users\\John Smith\\x", @"C:\\Users\\<user>\\x")]
    [TestCase("/home/bob: denied, see a/b", "/home/<user>: denied, see a/b")]
    [TestCase("'/home/bob' missing", "'/home/<user>' missing")]
    public void RedactionTakesTheWholeUserName(string text, string expected) =>
        Assert.That(ReportUpload.Redact(text), Is.EqualTo(expected));

    [Test]
    public void RedactionKnowsLongerNamesAreOtherFolders()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string logs = ChestDiagnostics.Directory!;
        // Someone else on this computer whose name starts with yours
        Assert.That(ReportUpload.Redact(home + @"ette\x"), Does.Not.Contain("ette"));
        Assert.That(ReportUpload.Redact(home + @" Smith\x"), Does.Not.Contain("Smith"));
        Assert.That(ReportUpload.Redact(logs + @"\x"), Is.EqualTo(@"<diagnostics>\x"));
        Assert.That(ReportUpload.Redact(logs + @" copy\x"), Does.Not.Contain("<diagnostics>"));
    }

    [Test]
    public void RedactionRemovesUserFoldersAndAddresses()
    {
        string text = ReportUpload.Redact(
            "at C:\\Users\\alice\\AppData\\Roaming\\mod.dll; /home/bob/.config/x; connect 203.0.113.5:2456, host 203.0.113.0, lan 192.168.1.20. Then 10.0.0.7; build 1.0.20.3.1; "
                + "server 5.9.12.4:2456; host 5.9.12.4; server 5.9.12.5; plugin Network 1.1.0.0; mscorlib, Version=4.0.0.0; version=1.3.16.2; 12:34:56.789; 00:42:27: line; "
                + "fe80::1ff:fe23:4567:890a; fdab::beef; loopback ::1; ::ffff:198.51.100.7; Bed::Interact"
        );

        Assert.That(!text.Contains("alice") && !text.Contains("bob"), "user names: " + text);
        Assert.That(
            text.Contains("C:\\Users\\<user>\\AppData") && text.Contains("connect <address>, host <address>, lan"),
            "placeholders: " + text
        );

        bool v4 =
            !text.Contains("203.0.113.5")
            && !text.Contains("203.0.113.0")
            && !text.Contains("192.168.1.20")
            && !text.Contains("5.9.12.4")
            && !text.Contains("5.9.12.5")
            && !text.Contains("10.0.0.7");

        bool v6 = !text.Contains("fe80") && !text.Contains("fdab") && !text.Contains("::1") && !text.Contains("198.51");

        Assert.That(v4 && v6, "addresses: " + text);

        bool versions =
            text.Contains("Network 1.1.0.0")
            && text.Contains("build 1.0.20.3.1")
            && text.Contains("Version=4.0.0.0")
            && text.Contains("version=1.3.16.2");

        bool names = text.Contains("12:34:56.789") && text.Contains("00:42:27: line") && text.Contains("Bed::Interact");

        Assert.That(versions && names, "versions, times and names kept: " + text);
    }

    [Test]
    public void RedactionReplacesKnownFolders()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.That(ReportUpload.Redact(Path.Combine(Paths.BepInExRootPath, "x.dll")), Is.EqualTo("<BepInEx>\\x.dll"));
        Assert.That(ReportUpload.Redact(Path.Combine(home, "x.dll")), Is.EqualTo("<home>\\x.dll"));
    }

    [Test]
    public void PreviousSessionReportSurvivesRestart()
    {
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        Call(typeof(DiagnosticReport), "SaveLatest", false);
        DiagnosticReport.PreservePrevious();
        string reports = Path.Combine(directory, "reports");
        Assert.That(!File.Exists(Path.Combine(reports, "DiagLayer-report-client-latest.md")), "latest moved aside");
        (string Text, long World, bool Clean, bool Sent)? previous = DiagnosticReport.Previous();
        Assert.That(previous != null && !previous.Value.Clean && !previous.Value.Sent, "unclean and unsent");
        DiagnosticReport.MarkPreviousSent();
        Assert.That(DiagnosticReport.Previous()?.Sent == true, "marked sent");
        DiagnosticReport.WorldShutdown();
        DiagnosticReport.PreservePrevious();
        Assert.That(DiagnosticReport.Previous()?.Clean == true, "a shutdown is clean");
    }

    // One player report from 31 days ago, with its index line
    private string Expired(string player)
    {
        Directory.CreateDirectory(submissions);
        string name = DateTime.UtcNow.AddDays(-31).ToString("yyyyMMddTHHmmssfff") + "-" + player + "-1-abcd.md";
        File.WriteAllText(Path.Combine(submissions, name), "x");
        string index = Path.Combine(submissions, "index.tsv");
        if (!File.Exists(index))
            File.WriteAllText(index, "received_utc\treference\tkind\tplayer\tplatform_id\tpeer\tfile\tnote\n");

        File.AppendAllText(index, "t\tr\treport\tp\th\t1\t" + name + "\tn\n");
        return Path.Combine(submissions, name);
    }

    private static string Save(string text, string kind) => (string)Call(typeof(DiagnosticReport), "Save", text, kind)!;

    private static Terminal Client()
    {
        isServer = false;
        AccessTools.Field(typeof(ZNet), "m_connectionStatus").SetValue(null, ZNet.ConnectionStatus.Connected);
        return Fake<Chat>();
    }

    private static void Submit(Terminal terminal, string text, bool previous = false)
    {
        printed.Clear();
        ReportUpload.Submit(terminal, "report", text, _ => "report " + text, null, ZDOID.None, previous);
    }

    private static ZPackage Packet(long request, string kind, string note, string name, string text)
    {
        (byte[] body, int length) = ReportUpload.Compress(text)!.Value;
        return Pack(request, kind, note, name, body, length);
    }

    private static ZPackage Pack(long request, string kind, string note, string name, byte[] body, int length) =>
        ReportUpload.Pack(request, kind, note, name, 99L, DateTime.UtcNow, null, ZDOID.None, body, length);

    private static ZPackage? Send(ZNetPeer from, ZPackage package)
    {
        sent.Clear();
        Call(typeof(ReportUpload), "Receive", from.m_rpc, new ZPackage(package.GetArray()));

        if (sent.Count == 0)
            return null;

        Assert.That(sent.Single().Method == "DiagLayer.ReportAck.v1", "acknowledgement name");
        var ack = new ZPackage(sent[0].Package.GetArray());
        Assert.That(ack.ReadInt() == 1, "acknowledgement format");
        return ack;
    }

    private static string Text(ZPackage package) => Encoding.UTF8.GetString(package.ReadByteArray());

    private static bool IsServer(ref bool __result)
    {
        __result = isServer;
        return false;
    }

    private static bool Invoked(string __0, object[] __1)
    {
        sent.Add((__0, (ZPackage)__1[0]));
        return false;
    }

    private static bool HostName(ref string __result)
    {
        __result = PlatformId;
        return false;
    }

    private static bool Printed(string __0)
    {
        printed.Add(__0);
        return false;
    }
}
