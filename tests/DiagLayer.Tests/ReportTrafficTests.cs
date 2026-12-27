using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using DiagLayer;
using HarmonyLib;
using NUnit.Framework;
using UnityEngine;
using static Fakes;

// Runs the report commands over the game's own ZRpc, with an in-memory pipe where the socket would be
[TestFixture]
public sealed class ReportTrafficTests
{
    private static readonly List<string> chat = [];
    private static readonly List<IEnumerator> routines = [];
    private static bool hosting;
    private static int routedSends;
    private static float now;
    private static string clipboard = "";

    private Harmony fixture = null!;
    private string directory = "";
    private Terminal terminal = null!;
    private ZNetPeer serverPeer = null!;
    private ZNetPeer clientPeer = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        fixture = new Harmony("DiagLayer.Tests.ReportTraffic");
        Hook(fixture, typeof(ZNet), "IsServer", IsServer);
        Hook(fixture, typeof(SystemInfo), "get_operatingSystem", Fakes.OperatingSystem);
        Hook(fixture, typeof(Time), "get_realtimeSinceStartup", Now);
        Hook(fixture, typeof(Terminal), "AddString", Print, [typeof(string)]);
        Hook(fixture, typeof(MonoBehaviour), "StartCoroutine", Start, [typeof(IEnumerator)]);
        fixture.Patch(
            AccessTools.Method(typeof(DiagnosticReport), "Deliver"),
            transpiler: new HarmonyMethod(AccessTools.Method(typeof(ReportTrafficTests), nameof(CopyHere)))
        );
        Hook(fixture, typeof(ZRoutedRpc), "InvokeRoutedRPC", Routed, [typeof(string), typeof(object[])]);
        Hook(fixture, typeof(Component), "get_transform", Fakes.Transform);
        terminal = Fake<Chat>();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        ResetDiagnostics();
        fixture.UnpatchSelf();
        AccessTools.Field(typeof(ZNet), "m_instance").SetValue(null, null);
        AccessTools.Field(typeof(ZRoutedRpc), "s_instance").SetValue(null, null);
        AccessTools.Field(typeof(ZNet), "m_connectionStatus").SetValue(null, ZNet.ConnectionStatus.None);
    }

    [SetUp]
    public void SetUp()
    {
        chat.Clear();
        routines.Clear();
        hosting = false;
        routedSends = 0;
        now += 1000f;
        clipboard = "";
        directory = Sandbox("traffic");
        ChestDiagnostics.Configure(directory, false, 1L << 20);
        // Forget what the server said and who asked in the test before
        DiagnosticReport.GameStarted();

        (Pipe near, Pipe far) = Pipe.Pair();
        serverPeer = new ZNetPeer(near, true) { m_uid = 1, m_playerName = "" };
        clientPeer = new ZNetPeer(far, false) { m_uid = 7, m_playerName = "Talent" };
        ZNet net = Fake<ZNet>();
        AccessTools.Field(typeof(ZNet), "m_peers").SetValue(net, new List<ZNetPeer> { serverPeer, clientPeer });
        AccessTools.Field(typeof(ZNet), "m_instance").SetValue(null, net);
        AccessTools.Field(typeof(ZNet), "m_connectionStatus").SetValue(null, ZNet.ConnectionStatus.Connected);
        AccessTools.Field(typeof(ZRoutedRpc), "s_instance").SetValue(null, new ZRoutedRpc(false));
        Plugin.Instance = Fake<Plugin>();
    }

    [TearDown]
    public void TearDown()
    {
        // Let a report that is still waiting for the server run out, or the next test can't start one
        now += 60f;
        Finish();
        Plugin.Instance = null;
        ChestDiagnostics.Disable();
    }

    [Test]
    public void JoiningAWorldSendsNothingToTheServer()
    {
        AsClient(() => Hooked("GameStarted"));
        AsClient(() => Hooked("Connected", serverPeer));
        AsClient(() => Hooked("PeerAdded", serverPeer));
        AsClient(Spawn);
        Assert.That(routedSends, Is.Zero, "routed messages sent by the client");
        Assert.That(((Pipe)serverPeer.m_socket).Sent, Is.Zero, "direct messages sent by the client");
    }

    [Test]
    public void ServerSaysWhetherItTakesReportsWhenAClientConnects()
    {
        Connect();
        Assert.That(DiagnosticReport.Snapshot(false, null), Does.Contain("- Server: DiagLayer "));
        Assert.That(
            AsServer(() => DiagnosticReport.Snapshot(false, null)),
            Does.Contain("## Connected peers").And.Contain("- 7 Talent")
        );
    }

    [Test]
    public void GreetingThatGetsThereBeforePeerInfoIsStillHeard()
    {
        // ServerSync holds the server's PeerInfo back while a player joins, so the greeting overtakes it
        AsClient(() => Hooked("Connected", serverPeer));
        AsServer(() => Hooked("PeerAdded", clientPeer));
        Pump();
        AsClient(() => Hooked("PeerAdded", serverPeer));
        Assert.That(DiagnosticReport.Snapshot(false, null), Does.Contain("- Server: DiagLayer "));
    }

    [Test]
    public void ReportBringsBackTheServersHalf()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        Connect();
        Collect();
        Assert.That(routines, Has.Count.EqualTo(1));
        Pump();
        Finish();
        Assert.That(clipboard, Does.Contain("# DiagLayer diagnostic report (client)"));
        Assert.That(clipboard, Does.Contain("---").And.Not.Contain("# Server report unavailable"));
    }

    [Test]
    public void SecondReportWaitsForTheFirst()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        Connect();
        Collect();
        Collect();
        Assert.That(routines, Has.Count.EqualTo(1), "one report in flight");
        Assert.That(chat.Last(), Does.Contain("still waiting for the server's half"));
        Pump();
        Finish();
        Assert.That(clipboard, Does.Not.Contain("# Server report unavailable"), "first report kept its server half");
        now += 60;
        Collect();
        Assert.That(routines, Has.Count.EqualTo(1), "next report allowed");
    }

    [Test]
    public void SilentServerStillLeavesTheClientsHalf()
    {
        Connect();
        Collect();
        now += 11;
        Finish();
        Assert.That(clipboard, Does.Contain("Status: no reply within 10 seconds. The server writes `BepInEx/"));
    }

    [Test]
    public void ForgedRoutedRequestCannotUseUpAnotherPlayersTurn()
    {
        using var access = ScopedOverride.ServerAccess(DiagnosticReport.Access.Everyone);
        var routed = new ZRoutedRpc(true);
        AccessTools.Field(typeof(ZRoutedRpc), "s_instance").SetValue(null, routed);
        AsServer(() => Hooked("GameStarted"));
        Connect();
        // The attacker's own connection, with the victim's peer ID written into the packet
        AsServer(() => Forge(routed, "DiagLayer.ReportRequest.v1", 7, package => package.Write(1L)));
        Collect();
        Pump();
        Finish();
        Assert.That(clipboard, Does.Contain("---").And.Not.Contain("# Server report unavailable"));
        Assert.That(clipboard, Does.Not.Contain("seconds ago"), "peer 7 still had its turn");
    }

    [Test]
    public void ForgedRoutedHelloCannotSpeakForTheServer()
    {
        var routed = new ZRoutedRpc(false);
        AccessTools.Field(typeof(ZRoutedRpc), "s_instance").SetValue(null, routed);
        Hooked("GameStarted");
        Forge(
            routed,
            "DiagLayer.Hello.v1",
            1,
            package =>
            {
                var hello = new ZPackage();
                hello.Write("forged");
                hello.Write(true);
                package.Write(hello);
            }
        );
        Assert.That(ReportUpload.ServerAccepts, Is.False);
        Assert.That(
            DiagnosticReport.Snapshot(false, null),
            Does.Contain("- Server: no diagnostics reply this session")
        );
    }

    [Test]
    public void OversizedReplyIsRefusedBeforeItIsRead()
    {
        Connect();
        Collect();
        var reply = new ZPackage();
        reply.Write((long)AccessTools.Field(typeof(DiagnosticReport), "request").GetValue(null));
        reply.Write(true);
        reply.Write(int.MaxValue);
        clientPeer.m_rpc.Invoke("DiagLayer.ReportReply.v2", reply);
        AsClient(() => Drain(serverPeer));
        now += 11;
        Finish();
        Assert.That(clipboard, Does.Contain("# Server report unavailable"));
        Assert.That(clipboard, Does.Contain("field length out of range"));
    }

    [Test]
    public void PlayerNameCannotAddLinesToTheServersReport()
    {
        ChestDiagnostics.Configure(directory, true, 1L << 20);
        clientPeer.m_playerName = "Talent\n## Forged";
        Assert.That(
            AsServer(() => DiagnosticReport.Snapshot(false, null)).Split('\n').Select(line => line.Trim()),
            Has.None.StartsWith("## Forged")
        );
    }

    [Test]
    public void HostingPlayersReportIsTheServersReport()
    {
        hosting = true;
        Collect();
        Assert.That(clipboard, Does.Contain("this game hosts the world").And.Contain("## Connected peers"));
        Assert.That(clipboard, Does.Contain("- 7 Talent").And.Not.Contain("# Server report unavailable"));
    }

    [Test]
    public void SpawningAndMarkingSaveARecoveryCopy()
    {
        string latest = Path.Combine(directory, "reports", "DiagLayer-report-client-latest.md");
        AsClient(Spawn);
        Assert.That(File.Exists(latest), "saved on spawn");
        Assert.That(File.ReadAllText(latest), Does.Contain(" clean no -->"));
        Call(typeof(DiagnosticReport), "MarkCommand", terminal, "right before the crash");
        Assert.That(File.ReadAllText(latest), Does.Contain("right before the crash"));
    }

    [Test]
    public void UnloadingTakesCommandsAndHandlersWithIt()
    {
        var table =
            (Dictionary<string, Terminal.ConsoleCommand>)AccessTools.Field(typeof(Terminal), "commands").GetValue(null);
        var before = new Dictionary<string, Terminal.ConsoleCommand>(table);
        try
        {
            DiagnosticReport.RegisterCommands();
            Connect();
            Assert.That(table.Keys, Does.Contain("dl_report").And.Contain("dl_mark"));
            // Someone else took over this name after us
            var other = new Terminal.ConsoleCommand("dl_mark", "other mod", _ => { });
            AccessTools.Method(typeof(Plugin), "OnDestroy").Invoke(Fake<Plugin>(), null);
            Assert.That(table.ContainsKey("dl_report"), Is.False, "own command removed");
            Assert.That(table["dl_mark"], Is.SameAs(other), "another mod's command left alone");
            Assert.That(Handlers(serverPeer) + Handlers(clientPeer), Is.Zero, "handlers left on live connections");
        }
        finally
        {
            table.Clear();
            foreach (KeyValuePair<string, Terminal.ConsoleCommand> entry in before)
                table.Add(entry.Key, entry.Value);
        }
    }

    private void Connect()
    {
        AsClient(() => Hooked("Connected", serverPeer));
        AsServer(() => Hooked("PeerAdded", clientPeer));
        Pump();
        AsClient(() => Hooked("PeerAdded", serverPeer));
    }

    private void Collect() => Call(typeof(DiagnosticReport), "Collect", terminal);

    private void Pump()
    {
        AsServer(() => Drain(clientPeer));
        AsClient(() => Drain(serverPeer));
    }

    // Calls the private receive loop's handler for everything waiting on this end of the pipe
    private static void Drain(ZNetPeer peer)
    {
        for (ZPackage package = peer.m_socket.Recv(); package != null; package = peer.m_socket.Recv())
            AccessTools.Method(typeof(ZRpc), "HandlePackage").Invoke(peer.m_rpc, [package]);
    }

    private static void Finish()
    {
        foreach (IEnumerator routine in routines.ToArray())
        {
            for (int step = 0; step < 3 && routine.MoveNext(); step++) { }
        }

        routines.Clear();
    }

    private static int Handlers(ZNetPeer peer) =>
        ((IDictionary)AccessTools.Field(typeof(ZRpc), "m_functions").GetValue(peer.m_rpc)).Count;

    private static void Forge(ZRoutedRpc routed, string method, long sender, Action<ZPackage> write)
    {
        var data = new ZRoutedRpc.RoutedRPCData { m_senderPeerID = sender, m_methodHash = method.GetStableHashCode() };
        write(data.m_parameters);
        data.m_parameters.SetPos(0);
        var package = new ZPackage();
        data.Serialize(package);
        AccessTools
            .Method(typeof(ZRoutedRpc), "RPC_RoutedRPC")
            .Invoke(routed, [null, new ZPackage(package.GetArray())]);
    }

    private void Spawn()
    {
        Player player = Fake<Player>();
        ZNetView view = Fake<ZNetView>();
        var zdo = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO));
        zdo.m_uid = new ZDOID(100, NextId());
        AccessTools.Field(typeof(ZNetView), "m_zdo").SetValue(view, zdo);
        AccessTools.Field(typeof(Player), "m_nview").SetValue(player, view);
        AccessTools.Field(typeof(Character), "m_nview").SetValue(player, view);
        AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, player);
        try
        {
            Hooked("Spawned", player);
        }
        finally
        {
            AccessTools.Field(typeof(Player), "m_localPlayer").SetValue(null, null);
        }
    }

    [Test]
    public void FailingReportDoesNotStopTheGameShuttingDown()
    {
        var broken = new Harmony("DiagLayer.Tests.ReportTraffic.Broken");
        Hook(broken, typeof(ZNet), "IsServer", Broken);
        try
        {
            // The game saves the world after this hook, so nothing may come out of it
            Assert.DoesNotThrow(() => Hooked("ShuttingDown"));
            Assert.That(
                !File.Exists(Path.Combine(directory, "reports", "DiagLayer-report-client-latest.md")),
                "the report did fail"
            );
        }
        finally
        {
            broken.UnpatchSelf();
        }
    }

    private static bool Broken() => throw new InvalidOperationException("fixture");

    private static void Hooked(string hook, params object[] arguments) =>
        Call(typeof(DiagnosticsPatch), hook, arguments);

    private static void AsClient(Action action)
    {
        hosting = false;
        action();
    }

    private static void AsServer(Action action) =>
        AsServer(() =>
        {
            action();
            return 0;
        });

    private static T AsServer<T>(Func<T> action)
    {
        hosting = true;
        try
        {
            return action();
        }
        finally
        {
            hosting = false;
        }
    }

    private static bool IsServer(ref bool __result)
    {
        __result = hosting;
        return false;
    }

    private static bool Now(ref float __result)
    {
        __result = now;
        return false;
    }

    private static bool Print(string __0)
    {
        chat.Add(__0);
        return false;
    }

    // Unity runs a coroutine up to its first yield before StartCoroutine returns
    private static bool Start(IEnumerator __0)
    {
        __0.MoveNext();
        routines.Add(__0);
        return false;
    }

    // GUIUtility can't even load without the engine, so send the clipboard text here
    private static IEnumerable<CodeInstruction> CopyHere(IEnumerable<CodeInstruction> code)
    {
        foreach (CodeInstruction line in code)
        {
            if (line.operand is MethodInfo { Name: "set_systemCopyBuffer" })
                line.operand = AccessTools.Method(typeof(ReportTrafficTests), nameof(Copy));

            yield return line;
        }
    }

    private static void Copy(string text) => clipboard = text;

    private static bool Routed()
    {
        routedSends++;
        return false;
    }

    private sealed class Pipe : ISocket
    {
        private readonly Queue<byte[]> inbox = new Queue<byte[]>();
        private Pipe other = null!;

        internal int Sent { get; private set; }

        internal static (Pipe Near, Pipe Far) Pair()
        {
            var near = new Pipe();
            var far = new Pipe { other = near };
            near.other = far;
            return (near, far);
        }

        public void Send(ZPackage pkg)
        {
            Sent++;
            other.inbox.Enqueue(pkg.GetArray());
        }

        public ZPackage Recv() => inbox.Count == 0 ? null! : new ZPackage(inbox.Dequeue());

        public bool IsConnected() => true;

        public int GetSendQueueSize() => 0;

        public int GetCurrentSendRate() => 0;

        public bool IsHost() => false;

        public void Dispose() { }

        public bool GotNewData() => inbox.Count > 0;

        public void Close() { }

        public string GetEndPointString() => "pipe";

        public void GetAndResetStats(out int totalSent, out int totalRecv) => totalSent = totalRecv = 0;

        public void GetConnectionQuality(
            out float localQuality,
            out float remoteQuality,
            out int ping,
            out float outByteSec,
            out float inByteSec
        )
        {
            localQuality = remoteQuality = outByteSec = inByteSec = 0;
            ping = 0;
        }

        public ISocket Accept() => null!;

        public int GetHostPort() => 0;

        public bool Flush() => true;

        public string GetHostName() => "76561198000000001";

        public void VersionMatch() { }
    }
}
