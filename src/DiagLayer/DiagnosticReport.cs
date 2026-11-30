using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using UnityEngine;

namespace DiagLayer
{
    // /dl_report, /dl_mark, and /dl_report last. Builds the markdown report, grabs the server half,
    // copies to clipboard, and pushes uploads through ReportUpload.
    internal static class DiagnosticReport
    {
        internal enum Access
        {
            Nobody,
            Admins,
            Everyone,
        }

        private sealed class Error
        {
            internal string Source = "";
            internal string Level = "";
            internal string Text = "";
            internal int Count;
            internal DateTime First;
            internal DateTime Last;
            internal string[] Context = [];
        }

        private sealed class Budget
        {
            internal int Findings;
            internal int Context;
            internal int Errors;
            internal int ErrorText;
            internal int Recent;
        }

        private const string HelloRpc = "DiagLayer.Hello.v1";
        private const string RequestRpc = "DiagLayer.ReportRequest.v1";
        private const string ReplyRpc = "DiagLayer.ReportReply.v1";
        private const string ProbeRpc = "DiagLayer.ReportProbe.v1";
        private const int ReplyLimit = 96 * 1024;
        private const float RequestInterval = 10f;
        private const int ReportsRetained = 30;
        private const int ErrorLimit = 40;
        private const int StartupLimit = 300;

        // Don't prune these three filenames with the timestamped reports
        private const string LatestSuffix = "latest";
        private const string PreviousSuffix = "previous";
        private const string SentSuffix = "previous-sent";
        private static readonly string[] Pinned = [LatestSuffix, PreviousSuffix, SentSuffix];

        private static readonly Budget Full = new Budget
        {
            Findings = 60,
            Context = 12,
            Errors = 30,
            ErrorText = 2500,
            Recent = 60,
        };

        private static readonly Budget Compact = new Budget
        {
            Findings = 20,
            Context = 6,
            Errors = 12,
            ErrorText = 1200,
            Recent = 20,
        };

        private static readonly string[] Relevant =
        [
            Plugin.Guid,
            KnownMods.CrossModCompat,
            KnownMods.DeepNorthCompat,
            KnownMods.MultiUserChest,
            KnownMods.QuickStack,
            KnownMods.CraftyBoxes,
            KnownMods.AaaCrafting,
            KnownMods.ReforgedPotential,
            KnownMods.ImpactfulSkills,
            KnownMods.Vpo,
            KnownMods.Vcp,
            KnownMods.ValheimTune,
            KnownMods.BetterMap,
            KnownMods.Cartography,
            KnownMods.TeleportEverything,
            KnownMods.SteadyFrame,
            KnownMods.FarLands,
        ];

        private static readonly object gate = new object();
        private static readonly List<string> startup = [];

        private static readonly Dictionary<string, Error> errors = new Dictionary<string, Error>(
            StringComparer.Ordinal
        );

        private static readonly Dictionary<long, string> hellos = [];
        private static readonly Dictionary<long, (Vector3 Point, ZDOID Looked)> probes = [];
        private static readonly Dictionary<long, float> answered = [];
        private static int droppedErrors;
        private static int writtenVersion = -1;
        private static string? serverHello;
        private static long request;
        private static string? serverReport;
        private static string serverStatus = "";
        private static float nextAutoWrite;
        private static bool hinted;

        // Keep Footer and FooterLine in sync
        private static readonly Regex Footer = new Regex(
            @"<!-- DiagLayer session (\w+) world (-?\d+) clean (yes|no) -->\s*$"
        );

        private static string FooterLine(string session, long world, bool clean) =>
            "<!-- DiagLayer session "
            + session
            + " world "
            + world.ToString(CultureInfo.InvariantCulture)
            + " clean "
            + (clean ? "yes" : "no")
            + " -->";

        internal static Access ServerAccess = Access.Admins;

        private static Listener? listener;

        private sealed class Listener : ILogListener
        {
            public void LogEvent(object sender, LogEventArgs eventArgs) =>
                Capture(eventArgs.Source?.SourceName ?? "", eventArgs.Level, eventArgs.Data?.ToString() ?? "");

            public void Dispose() { }
        }

        internal static void Listen()
        {
            lock (gate)
            {
                if (listener != null)
                    return;

                listener = new Listener();
                BepInEx.Logging.Logger.Listeners.Add(listener);
            }
        }

        internal static void StopListening()
        {
            lock (gate)
            {
                if (listener == null)
                    return;

                BepInEx.Logging.Logger.Listeners.Remove(listener);
                listener = null;
            }
        }

        internal static void Capture(string source, LogLevel level, string text)
        {
            if (ChestDiagnostics.Recording)
                return;

            bool own = source is Plugin.Guid or KnownMods.CrossModCompat or KnownMods.DeepNorthCompat;
            bool error = IsError(level, text);
            if (!own && !error)
                return;

            DateTime now = DateTime.UtcNow;
            Error? created = null;

            lock (gate)
            {
                if (own)
                    AddStartup(now, level, text);

                if (error)
                    created = CountError(source, level, text, now);
            }

            if (created == null)
                return;

            // DO NOT move this inside lock (gate) unless you enjoy deadlocks.
            // ChestDiagnostics logs while holding its own lock.
            string[] context = ChestDiagnostics.RecentLines(5);
            lock (gate)
                created.Context = context;

            ChestDiagnostics.RecordText("log-error", source + " " + level + ": " + Clip(text.Split('\n')[0], 300));
        }

        private static bool IsError(LogLevel level, string text) =>
            (level & (LogLevel.Error | LogLevel.Fatal)) != 0
            || text.IndexOf("Exception", StringComparison.Ordinal) >= 0
            || text.IndexOf("Failed to find rpc method", StringComparison.Ordinal) >= 0;

        // Caller already holds gate
        private static void AddStartup(DateTime now, LogLevel level, string text)
        {
            startup.Add(now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + level + " " + Clip(text, 700));

            if (startup.Count > StartupLimit)
                startup.RemoveAt(StartupLimit / 3);
        }

        // Caller holds gate. Returns null for dupes or once we're over ErrorLimit.
        private static Error? CountError(string source, LogLevel level, string text, DateTime now)
        {
            string[] lines = text.Split('\n');

            string key =
                source
                + "|"
                + lines[0].Trim()
                + "|"
                + (lines.Skip(1).FirstOrDefault(line => line.Trim().Length > 0)?.Trim() ?? "");

            if (errors.TryGetValue(key, out Error existing))
            {
                existing.Count++;
                existing.Last = now;
                return null;
            }

            if (errors.Count >= ErrorLimit)
            {
                droppedErrors++;
                return null;
            }

            var created = new Error
            {
                Source = source,
                Level = level.ToString(),
                Text = text.TrimEnd(),
                Count = 1,
                First = now,
                Last = now,
            };

            errors[key] = created;
            return created;
        }

        internal static void RegisterCommands()
        {
            _ = new Terminal.ConsoleCommand(
                "dl_report",
                "DiagLayer: save a diagnostic report, send it to the server operator, and copy it with "
                    + "the server's report to the clipboard. Both describe the terrain, base areas and creatures "
                    + "where you stand. `dl_report last` sends the report from your previous session instead.",
                args =>
                {
                    if (args.Args.Length > 1 && string.Equals(args.Args[1], "last", StringComparison.OrdinalIgnoreCase))
                    {
                        SendPrevious(args.Context);
                    }
                    else
                    {
                        Collect(args.Context);
                    }
                }
            );

            _ = new Terminal.ConsoleCommand(
                "dl_mark",
                "DiagLayer: mark a problem now and send it to the server operator, "
                    + "for example: dl_mark chest showed old items",
                args => MarkCommand(args.Context, string.Join(" ", args.Args.Skip(1)))
            );
        }

        // Game.Start runs after ZRoutedRpc is up on both client and server
        internal static void GameStarted()
        {
            ZRoutedRpc.instance.Register<ZPackage>(HelloRpc, ReceiveHello);
            ZRoutedRpc.instance.Register<long>(RequestRpc, ReceiveRequest);
            ZRoutedRpc.instance.Register<ZPackage>(ReplyRpc, ReceiveReply);
            ZRoutedRpc.instance.Register<ZPackage>(ProbeRpc, ReceiveProbe);

            lock (gate)
            {
                hellos.Clear();
                probes.Clear();
                answered.Clear();
                serverHello = null;
            }

            ReportUpload.WorldStarted();
            ChestDiagnostics.Record("world-start", null, Environment(compact: true));
        }

        internal static void LocalPlayerSpawned(Player player)
        {
            if (ZNet.instance == null || ZNet.instance.IsServer() || ZRoutedRpc.instance == null)
                return;

            var packet = new ZPackage();
            packet.Write(player.GetPlayerName());
            packet.Write(player.GetPlayerID());
            packet.Write(CompatBridge.PatchOutcomes());
            ZRoutedRpc.instance.InvokeRoutedRPC(HelloRpc, packet);
        }

        // Routed RPC, swallow faults so ZRpc doesn't drop packets
        private static void ReceiveHello(long sender, ZPackage packet)
        {
            try
            {
                if (ZNet.instance.IsServer())
                    AnswerHello(sender, packet);
                else
                    ReadServerHello(sender, packet);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ReceiveHello", error);
            }
        }

        private static void AnswerHello(long sender, ZPackage packet)
        {
            string name = packet.ReadString();
            long playerId = packet.ReadLong();
            string patches = packet.ReadString();
            string summary = "player " + name + " (" + playerId + "); " + patches;
            lock (gate)
                hellos[sender] = summary;

            ChestDiagnostics.Record("peer-hello", null, "peer=" + sender + ";" + summary);
            var reply = new ZPackage();
            reply.Write(CompatBridge.PatchOutcomes());
            reply.Write(ReportUpload.Accepting);
            ZRoutedRpc.instance.InvokeRoutedRPC(sender, HelloRpc, reply);
        }

        private static void ReadServerHello(long sender, ZPackage packet)
        {
            string patches = packet.ReadString();
            bool accepts = packet.ReadBool();
            lock (gate)
                serverHello = patches;

            ReportUpload.ServerAccepts = accepts;
            ChestDiagnostics.Record(
                "server-hello",
                null,
                "server=" + sender + ";accepts_reports=" + accepts + ";" + patches
            );

            if (accepts)
                HintPrevious();
        }

        internal static void PeerDisconnecting(ZNetPeer peer)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer())
                return;

            ChestDiagnostics.Record("peer-disconnected", null, "peer=" + peer.m_uid + ";player=" + peer.m_playerName);

            lock (gate)
            {
                hellos.Remove(peer.m_uid);
                probes.Remove(peer.m_uid);
                answered.Remove(peer.m_uid);
            }

            ReportUpload.PeerGone(peer.m_uid);
        }

        internal static void WorldShutdown()
        {
            ChestDiagnostics.Record("world-shutdown", null);
            SaveLatest(clean: true);
        }

        // Tag latest with world id + clean flag so next launch knows if we crashed mid-session
        private static void SaveLatest(bool clean)
        {
            Save(
                Build(Full, includeServer: false)
                    + "\n"
                    + FooterLine(ChestDiagnostics.Session, CurrentWorld(), clean)
                    + "\n",
                LatestSuffix
            );
        }

        private static long CurrentWorld() => ZNet.instance != null && ZNet.World != null ? ZNet.World.m_uid : 0;

        // Rotate last session's latest -> previous before this run overwrites it
        internal static void PreservePrevious()
        {
            if (ChestDiagnostics.Directory == null)
                return;

            string latest = ReportPath(LatestSuffix);
            string previous = ReportPath(PreviousSuffix);
            string sent = ReportPath(SentSuffix);
            try
            {
                if (!File.Exists(latest))
                    return;

                if (File.Exists(previous))
                    File.Delete(previous);

                if (File.Exists(sent))
                    File.Delete(sent);

                File.Move(latest, previous);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                DiagLog.Error("DiagLayer could not keep the previous session's report: " + error);
            }
        }

        private static string ReportPath(string suffix) =>
            Path.Combine(ReportDirectory, ReportName(ChestDiagnostics.Role, suffix));

        private static string ReportName(string role, string suffix) =>
            "DiagLayer-report-" + role + "-" + suffix + ".md";

        internal static (string Path, string Text, long World, bool Clean, bool Sent)? Previous()
        {
            if (ChestDiagnostics.Directory == null)
                return null;

            foreach (
                (string path, bool sent) in new[]
                {
                    (ReportPath(PreviousSuffix), false),
                    (ReportPath(SentSuffix), true),
                }
            )
            {
                try
                {
                    if (!File.Exists(path))
                        continue;

                    string text = File.ReadAllText(path);
                    Match footer = Footer.Match(text);
                    // Old reports without a footer count as clean so we don't nag people to upload them
                    return footer.Success
                        ? (
                            path,
                            text,
                            long.Parse(footer.Groups[2].Value, CultureInfo.InvariantCulture),
                            footer.Groups[3].Value == "yes",
                            sent
                        )
                        : (path, text, 0L, true, sent);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException)
                {
                    return null;
                }
            }

            return null;
        }

        internal static void MarkPreviousSent(string path)
        {
            try
            {
                if (path == ReportPath(PreviousSuffix) && File.Exists(path))
                    File.Move(path, ReportPath(SentSuffix));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                DiagLog.Error("DiagLayer could not mark the previous session's report as sent: " + error);
            }
        }

        private static void HintPrevious()
        {
            if (hinted || !ReportUpload.Send)
                return;

            (string Path, string Text, long World, bool Clean, bool Sent)? previous = Previous();
            if (
                previous == null
                || previous.Value.Sent
                || previous.Value.Clean
                || previous.Value.World == 0
                || previous.Value.World != CurrentWorld()
            )
            {
                return;
            }

            hinted = true;

            if (Chat.instance != null)
            {
                Chat.instance.AddString(
                    "DiagLayer: your last session in this world ended unexpectedly. "
                        + "Type /dl_report last to send its report to the server."
                );
            }
        }

        private static void SendPrevious(Terminal context)
        {
            if (!ChestDiagnostics.Enabled)
            {
                context.AddString("DiagLayer is disabled in its config.");
                return;
            }

            if (!ReportUpload.Send)
            {
                context.AddString(
                    "DiagLayer: sending reports is off in this client's config (Send reports to server)."
                );
                return;
            }

            if (ZNet.instance == null || ZNet.instance.IsServer() || ZNet.instance.GetServerPeer() == null)
            {
                context.AddString("DiagLayer: join the server first, then type /dl_report last.");
                return;
            }

            (string Path, string Text, long World, bool Clean, bool Sent)? previous = Previous();
            if (previous == null)
            {
                context.AddString("DiagLayer: no report from a previous session was found.");
                return;
            }

            if (previous.Value.Sent)
            {
                context.AddString("DiagLayer: the previous session's report was already sent to the server.");
                return;
            }

            if (previous.Value.World != 0 && previous.Value.World != CurrentWorld())
            {
                context.AddString(
                    "DiagLayer: the previous session's report is from a different world. "
                        + "Join that world to send it."
                );
                return;
            }

            string text = previous.Value.Text;
            ReportUpload.Submit(context, ReportUpload.KindLast, "", _ => text, null, ZDOID.None, previous.Value.Path);
        }

        // Run once at startup and throw away the output so the first /dl_report doesn't hitch mid-game
        internal static void Prewarm()
        {
            if (!ChestDiagnostics.Enabled)
                return;

            try
            {
                Build(Full, includeServer: false);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("DiagnosticReport.Prewarm", error);
            }
        }

        // Periodic autosave so a crash still leaves something recent on disk
        internal static void Tick()
        {
            if (!ChestDiagnostics.Enabled)
                return;

            ReportUpload.Tick();

            try
            {
                ItemLedger.Tick();
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ItemLedger.Tick", error);
            }

            if (nextAutoWrite == 0)
                nextAutoWrite = Time.realtimeSinceStartup + 300f;

            if (Time.realtimeSinceStartup < nextAutoWrite)
                return;

            nextAutoWrite = Time.realtimeSinceStartup + 300f;

            if (ChestDiagnostics.Version == writtenVersion)
                return;

            writtenVersion = ChestDiagnostics.Version;
            // In menu / no world loaded, nothing to recover on crash
            SaveLatest(clean: ZNet.instance == null);
        }

        private static void MarkCommand(Terminal context, string note)
        {
            if (!ChestDiagnostics.Enabled)
            {
                context.AddString("DiagLayer is disabled in its config.");
                return;
            }

            if (note.Trim().Length == 0)
                note = "(no note)";

            string who = Player.m_localPlayer != null ? Player.m_localPlayer.GetPlayerName() : "local";
            ChestDiagnostics.Mark(who, note);
            string shared = ReportUpload.Redact(note);

            context.AddString("DiagLayer: marked \"" + note + "\". Reproduce if you can, then type /dl_report.");
            ReportUpload.Submit(
                context,
                ReportUpload.KindMarker,
                shared,
                compact => Snapshot(compact, null),
                null,
                ZDOID.None
            );
        }

        private static void Collect(Terminal context)
        {
            if (!ChestDiagnostics.Enabled)
            {
                context.AddString("DiagLayer is disabled in its config.");
                return;
            }

            ZRoutedRpc? server =
                ZNet.instance != null && !ZNet.instance.IsServer() && ZNet.instance.GetServerPeer() != null
                    ? ZRoutedRpc.instance
                    : null;

            string[]? probe = Probe(server, out Vector3? at, out ZDOID target);
            ReportUpload.Submit(context, ReportUpload.KindReport, "", compact => Snapshot(compact, probe), at, target);

            if (server != null)
                RequestServer(context, server, probe);
            else
            {
                lock (gate)
                {
                    serverReport = null;
                    serverStatus = ZNet.instance == null ? "not in a world" : "this peer is the server";
                }

                Deliver(context, probe);
            }
        }

        private static string[]? Probe(ZRoutedRpc? server, out Vector3? at, out ZDOID target)
        {
            at = null;
            target = ZDOID.None;
            Player player = Player.m_localPlayer;
            if (player == null || ZNet.instance == null)
                return null;

            Vector3 point = player.transform.position;
            Character looked = player.GetHoverCreature();
            target = looked == null ? ZDOID.None : looked.GetZDOID();
            at = point;
            string[]? probe = WorldProbe.Capture(point, target);

            if (server == null)
                return probe;

            var packet = new ZPackage();
            packet.Write(point);
            packet.Write(target);
            server.InvokeRoutedRPC(ProbeRpc, packet);
            return probe;
        }

        private static void RequestServer(Terminal context, ZRoutedRpc server, string[]? probe)
        {
            lock (gate)
            {
                request = DateTime.UtcNow.Ticks;
                serverReport = null;
                serverStatus = "no reply within 10 seconds";
            }

            server.InvokeRoutedRPC(RequestRpc, request);
            context.AddString("DiagLayer: collecting the server's report...");
            Plugin? plugin = Plugin.Instance;
            if (plugin != null)
            {
                plugin.StartCoroutine(Finish(context, request, probe));
            }
            else
            {
                lock (gate)
                    serverStatus = "plugin instance unavailable";
            }
        }

        private static void ReceiveProbe(long sender, ZPackage packet)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer())
                return;

            try
            {
                Vector3 point = packet.ReadVector3();
                ZDOID looked = packet.ReadZDOID();
                float sum = point.x + point.y + point.z;
                if (float.IsNaN(sum) || float.IsInfinity(sum))
                    return;

                lock (gate)
                    probes[sender] = (point, looked);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ReceiveProbe", error);
            }
        }

        private static IEnumerator Finish(Terminal context, long id, string[]? probe)
        {
            float until = Time.realtimeSinceStartup + 10f;
            while (Time.realtimeSinceStartup < until)
            {
                lock (gate)
                {
                    if (request != id || serverReport != null)
                        break;
                }

                yield return null;
            }

            Deliver(context, probe);
        }

        private static void Deliver(Terminal context, string[]? probe)
        {
            string text = Build(Full, includeServer: true, probe);
            string? path = Save(text, "combined");
            GUIUtility.systemCopyBuffer = text;
            // Dumb Valheim chat eats \v and \r in Windows paths as control chars, so flip them to forward slashes
            context.AddString(
                "DiagLayer: report copied to the clipboard ("
                    + (text.Length / 1024 + 1)
                    + " KB)."
                    + (path == null ? "" : " Saved to " + path.Replace('\\', '/'))
            );
        }

        private static void ReceiveRequest(long sender, long id)
        {
            try
            {
                if (ZNet.instance != null && ZNet.instance.IsServer())
                    AnswerRequest(sender, id);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ReceiveRequest", error);
            }
        }

        private static void AnswerRequest(long sender, long id)
        {
            if (Throttled(sender))
            {
                ChestDiagnostics.Record("report-request", null, "peer=" + sender + ";throttled=true");
                Reply(
                    sender,
                    id,
                    false,
                    "the server built a report for you less than "
                        + RequestInterval
                        + " seconds ago. Run the command again in a few seconds."
                );
                return;
            }

            ZNetPeer? peer = ZNet.instance.GetPeer(sender);

            bool allowed =
                ServerAccess == Access.Everyone
                || (
                    ServerAccess == Access.Admins && peer != null && ZNet.instance.IsAdmin(peer.m_socket.GetHostName())
                );

            (Vector3 Point, ZDOID Looked) wanted;
            bool asked;

            lock (gate)
            {
                asked = probes.TryGetValue(sender, out wanted);
                probes.Remove(sender);
            }

            string[]? probe = asked && allowed ? WorldProbe.Capture(wanted.Point, wanted.Looked) : null;
            string text = Build(Full, includeServer: false, probe);
            Save(text, "requested");

            if (allowed && Encoding.UTF8.GetByteCount(text) > ReplyLimit)
                text = Build(Compact, includeServer: false, probe);

            if (allowed && Encoding.UTF8.GetByteCount(text) > ReplyLimit)
                text = text.Substring(0, ReplyLimit / 2) + "\n\n(truncated to fit the network limit)\n";

            ChestDiagnostics.Record(
                "report-request",
                null,
                "peer=" + sender + ";player=" + peer?.m_playerName + ";allowed=" + allowed + ";access=" + ServerAccess
            );
            string audience = ServerAccess == Access.Admins ? "admins (adminlist.txt)" : "nobody";
            Reply(
                sender,
                id,
                allowed,
                allowed
                    ? text
                    : "The server saved its report in "
                        + ReportDirectory
                        + ". It sends reports only to "
                        + audience
                        + ". Change `Server report access` in the server's "
                        + "BepInEx/config/DiagLayer.cfg to allow this."
            );
        }

        // Drop the stashed probe too if throttled, next request will send a fresh one anyway
        private static bool Throttled(long sender)
        {
            float now = Time.realtimeSinceStartup;

            lock (gate)
            {
                if (answered.TryGetValue(sender, out float last) && now - last < RequestInterval)
                {
                    probes.Remove(sender);
                    return true;
                }

                answered[sender] = now;
            }

            return false;
        }

        private static void Reply(long sender, long id, bool allowed, string text)
        {
            var reply = new ZPackage();
            reply.Write(id);
            reply.Write(allowed);
            reply.Write(text);
            ZRoutedRpc.instance.InvokeRoutedRPC(sender, ReplyRpc, reply);
        }

        private static void ReceiveReply(long sender, ZPackage packet)
        {
            try
            {
                long id = packet.ReadLong();
                bool allowed = packet.ReadBool();
                string text = packet.ReadString();
                lock (gate)
                    StoreReply(id, allowed, text);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ReceiveReply", error);
            }
        }

        // Caller holds gate, ignore stale replies
        private static void StoreReply(long id, bool allowed, string text)
        {
            if (id != request)
                return;

            if (allowed)
            {
                serverReport = text;
                serverStatus = "received";
            }
            else
            {
                serverReport = "";
                serverStatus = "refused: " + text;
            }
        }

        private static string PluginVersion => typeof(Plugin).Assembly.GetName().Version.ToString(3);
        private static string ReportDirectory => Path.Combine(ChestDiagnostics.Directory ?? ".", "reports");

        private static bool IsPinned(string fileName) =>
            Array.Exists(Pinned, suffix => fileName.EndsWith("-" + suffix + ".md", StringComparison.Ordinal));

        internal static string? Save(string text, string kind)
        {
            if (ChestDiagnostics.Directory == null)
                return null;

            try
            {
                Directory.CreateDirectory(ReportDirectory);

                string path = ReportPath(
                    kind == LatestSuffix
                        ? LatestSuffix
                        : DateTime.UtcNow.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture) + "-" + kind
                );

                File.WriteAllText(path, text, new UTF8Encoding(false));

                foreach (
                    FileInfo old in new DirectoryInfo(ReportDirectory)
                        .GetFiles("DiagLayer-report-*.md")
                        .Where(file => !IsPinned(file.Name))
                        .OrderByDescending(file => file.LastWriteTimeUtc)
                        .Skip(ReportsRetained)
                )
                {
                    old.Delete();
                }

                return path;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                DiagLog.Error("DiagLayer could not save a report: " + error);
                return null;
            }
        }

        internal static string Build(bool includeServer) => Build(Full, includeServer);

        internal static string Snapshot(bool compact, string[]? probe) =>
            Build(compact ? Compact : Full, includeServer: false, probe);

        private static string Build(Budget budget, bool includeServer, string[]? probe = null)
        {
            ChestDiagnostics.SessionSnapshot snapshot = ChestDiagnostics.Snapshot(budget.Recent);
            var b = new StringBuilder();
            string role = ChestDiagnostics.Role;
            DateTime now = DateTime.UtcNow;
            b.Append("# DiagLayer diagnostic report (").Append(role).AppendLine(")").AppendLine();
            b.AppendLine(
                    "Times are UTC. Chest IDs match across peers; "
                        + "owner and peer values are network session IDs. Detailed event logs: `"
                        + (ChestDiagnostics.Directory ?? "disabled")
                        + "`."
                )
                .AppendLine();
            b.AppendLine(
                    "Event lines read `time [severity] event [operation] chest=<id> owner=self|none|<peer> "
                        + "rev=<data revision>/<loaded revision> use=<local>/<replicated> "
                        + "payload=<item data hash> items=<name:quality:world level=count> | details`. "
                        + "A chest shows current contents when both revisions match. Finding blocks list "
                        + "that chest's earlier events, then the finding after `>`."
                )
                .AppendLine();
            Overview(b, snapshot, role, now);
            ProbeSection(b, probe);
            Markers(b, snapshot, budget);
            Findings(b, snapshot, budget);
            Errors(b, budget);

            if (role == "server" && ZNet.instance != null)
                Peers(b);

            Activity(b, snapshot);
            Tail(b, snapshot);
            ServerReport(b, includeServer);
            return b.ToString();
        }

        private static void Overview(
            StringBuilder b,
            ChestDiagnostics.SessionSnapshot snapshot,
            string role,
            DateTime now
        )
        {
            b.AppendLine("## Overview").AppendLine();
            b.AppendLine(
                "- Generated "
                    + now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + "; session "
                    + ChestDiagnostics.Session
                    + " started "
                    + ChestDiagnostics.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + " ("
                    + (int)(now - ChestDiagnostics.Started).TotalMinutes
                    + " min ago)."
            );
            b.AppendLine("- " + Environment(compact: false));

            lock (gate)
            {
                if (role == "client")
                {
                    b.AppendLine(
                        "- Server: "
                            + (serverHello ?? "no diagnostics reply this session (server diagnostics may be disabled).")
                    );
                }
            }

            b.AppendLine(
                "- Findings: "
                    + ChestDiagnostics.Problems
                    + " problems, "
                    + ChestDiagnostics.Warnings
                    + " warnings"
                    + (snapshot.Dropped > 0 ? " (" + snapshot.Dropped + " middle findings omitted)" : "")
                    + ". Errors: "
                    + ErrorSummary()
                    + ". Markers: "
                    + snapshot.Markers.Length
                    + "."
            );

            if (snapshot.Failures.Length > 0)
                b.AppendLine("- Diagnostics faults: " + string.Join("; ", snapshot.Failures));

            b.AppendLine();
        }

        private static void ProbeSection(StringBuilder b, string[]? probe)
        {
            if (probe == null)
                return;

            b.AppendLine("## World probe").AppendLine();
            b.AppendLine(WorldProbe.Legend).AppendLine();
            Block(b, probe);
        }

        private static void Markers(StringBuilder b, ChestDiagnostics.SessionSnapshot snapshot, Budget budget)
        {
            if (snapshot.Markers.Length == 0)
                return;

            b.AppendLine("## Player markers").AppendLine();

            foreach (ChestDiagnostics.Marker marker in snapshot.Markers)
            {
                b.AppendLine(
                        "### "
                            + marker.Utc.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                            + " "
                            + marker.Who
                            + ": "
                            + marker.Note
                    )
                    .AppendLine();

                if (marker.Activity.Length > 0)
                {
                    b.AppendLine("Item movements in the 20 minutes before:").AppendLine();
                    Block(b, marker.Activity.Skip(Math.Max(0, marker.Activity.Length - budget.Recent)));
                    b.AppendLine("Events in the 90 seconds before:").AppendLine();
                }

                Block(b, marker.Context.Skip(Math.Max(0, marker.Context.Length - budget.Recent)));
            }
        }

        private static void Findings(StringBuilder b, ChestDiagnostics.SessionSnapshot snapshot, Budget budget)
        {
            b.AppendLine("## Problems and warnings").AppendLine();

            if (snapshot.Findings.Length == 0)
                b.AppendLine("None recorded.").AppendLine();

            ChestDiagnostics.Finding[] shown = snapshot
                .Findings.Skip(Math.Max(0, snapshot.Findings.Length - budget.Findings))
                .ToArray();

            if (shown.Length < snapshot.Findings.Length)
            {
                b.AppendLine("Showing the newest " + shown.Length + " of " + snapshot.Findings.Length + ".")
                    .AppendLine();
            }

            foreach (ChestDiagnostics.Finding finding in shown)
            {
                b.AppendLine(
                        "### "
                            + finding.Severity.ToString().ToUpperInvariant()
                            + " "
                            + finding.Kind
                            + " at "
                            + finding.Utc.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
                    )
                    .AppendLine();
                Block(
                    b,
                    finding
                        .Context.Skip(Math.Max(0, finding.Context.Length - budget.Context))
                        .Concat(new[] { "> " + finding.Line })
                        .Concat(
                            finding.Extra.Length == 0 ? Array.Empty<string>() : [Clip(finding.Extra, budget.ErrorText)]
                        )
                );
            }
        }

        private static void Errors(StringBuilder b, Budget budget)
        {
            b.AppendLine("## Errors and exceptions from all mods").AppendLine();
            Error[] errorList;
            lock (gate)
                errorList = errors.Values.OrderBy(error => error.First).ToArray();

            if (errorList.Length == 0)
                b.AppendLine("None recorded.").AppendLine();

            foreach (Error error in errorList.Skip(Math.Max(0, errorList.Length - budget.Errors)))
            {
                b.AppendLine(
                        "### "
                            + error.Level
                            + " from "
                            + (error.Source.Length == 0 ? "unknown" : error.Source)
                            + ", "
                            + error.Count
                            + "x, first "
                            + error.First.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                            + ", last "
                            + error.Last.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                    )
                    .AppendLine();
                Block(b, new[] { Clip(error.Text, budget.ErrorText) });

                if (error.Context.Length > 0)
                {
                    b.AppendLine("Events before the first occurrence:").AppendLine();
                    Block(b, error.Context);
                }
            }
        }

        private static void Peers(StringBuilder b)
        {
            b.AppendLine("## Connected peers").AppendLine();

            lock (gate)
            {
                foreach (ZNetPeer peer in ZNet.instance.GetPeers())
                {
                    b.AppendLine(
                        "- "
                            + peer.m_uid
                            + " "
                            + peer.m_playerName
                            + ": "
                            + (
                                hellos.TryGetValue(peer.m_uid, out string hello)
                                    ? hello
                                    : "no diagnostics hello (peer diagnostics may be disabled)."
                            )
                    );
                }
            }

            b.AppendLine();
        }

        private static void Activity(StringBuilder b, ChestDiagnostics.SessionSnapshot snapshot)
        {
            if (snapshot.Activity.Length == 0)
                return;

            b.AppendLine("## Item movements").AppendLine();
            b.AppendLine(
                    "Quick Stack, restock and crafting results and other changes to the player's items, "
                        + "newest last. `operation-settled` nets a burst of presses after MultiUserChest returns "
                        + "what a chest could not hold; `unaccounted` must be `none`."
                )
                .AppendLine();
            Block(b, snapshot.Activity);
        }

        private static void Tail(StringBuilder b, ChestDiagnostics.SessionSnapshot snapshot)
        {
            b.AppendLine("## Recent events").AppendLine();
            Block(b, snapshot.Recent);
            b.AppendLine("## Event counts").AppendLine();
            b.AppendLine(string.Join(", ", snapshot.Counts.Select(entry => entry.Key + " " + entry.Value)))
                .AppendLine();
            b.AppendLine("## DiagLayer log").AppendLine();
            lock (gate)
                Block(b, startup.ToArray());

            b.AppendLine("## Settings and mods").AppendLine();
            b.AppendLine("- " + Settings());
            b.AppendLine("- Relevant mods: " + RelevantMods());
            b.AppendLine(
                "- All plugins: "
                    + string.Join(
                        ", ",
                        Chainloader
                            .PluginInfos.Values.OrderBy(info => info.Metadata.GUID, StringComparer.OrdinalIgnoreCase)
                            .Select(info => info.Metadata.GUID + " " + info.Metadata.Version)
                    )
            );
            b.AppendLine();
        }

        private static void ServerReport(StringBuilder b, bool includeServer)
        {
            if (!includeServer)
                return;

            string status;
            string? server;

            lock (gate)
            {
                status = serverStatus;
                server = serverReport;
            }

            b.AppendLine("---").AppendLine();

            if (!string.IsNullOrEmpty(server))
            {
                b.Append(server);
            }
            else
            {
                b.AppendLine("# Server report unavailable")
                    .AppendLine()
                    .AppendLine(
                        "Status: "
                            + status
                            + ". The server writes `BepInEx/"
                            + Plugin.DefaultDiagnosticsFolder
                            + "/reports/"
                            + ReportName("server", LatestSuffix)
                            + "` every five minutes and on shutdown; attach that file instead."
                    );
            }
        }

        private static string ErrorSummary()
        {
            lock (gate)
            {
                return errors.Count
                    + " unique, "
                    + errors.Values.Sum(error => error.Count)
                    + " total"
                    + (droppedErrors > 0 ? ", " + droppedErrors + " more not kept" : "");
            }
        }

        private static string Environment(bool compact)
        {
            string text =
                "DiagLayer "
                + PluginVersion
                + " "
                + ChestDiagnostics.Role
                + "; Valheim "
                + global::Version.GetVersionString()
                + "; peer "
                + (ZDOMan.instance == null ? "none" : ZDOMan.GetSessionID().ToString(CultureInfo.InvariantCulture));

            if (Player.m_localPlayer != null)
            {
                text +=
                    "; player "
                    + Player.m_localPlayer.GetPlayerName()
                    + " ("
                    + Player.m_localPlayer.GetPlayerID()
                    + ")";
            }

            if (compact)
                return text;

            return text + "; game assembly " + Hash(typeof(ZNet).Assembly.Location) + "; " + SystemInfo.operatingSystem;
        }

        private static string Settings()
        {
            string? compat = CompatBridge.ChestSettingsSummary();
            string baseSettings = "server report access " + ServerAccess + "; tracked chests " + ContainerTracker.Count;
            return string.IsNullOrEmpty(compat) ? baseSettings : compat + "; " + baseSettings;
        }

        private static string RelevantMods() =>
            string.Join(
                ", ",
                Relevant.Select(guid =>
                    Chainloader.PluginInfos.TryGetValue(guid, out BepInEx.PluginInfo? info)
                        ? guid + " " + info.Metadata.Version + " sha256:" + Hash(info.Location)
                        : guid + " absent"
                )
            );

        internal static string Hash(string path)
        {
            try
            {
                return DiagLog.Sha256(path).Substring(0, 16);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return "unreadable";
            }
        }

        private static void Block(StringBuilder b, IEnumerable<string> lines)
        {
            b.AppendLine("```text");

            foreach (string line in lines)
                b.AppendLine(line.Replace("```", "'''"));

            b.AppendLine("```").AppendLine();
        }

        private static string Clip(string value, int length) =>
            value.Length <= length ? value : value.Substring(0, length) + "...";

        internal static void Clear()
        {
            lock (gate)
            {
                startup.Clear();
                errors.Clear();
                droppedErrors = 0;
                hellos.Clear();
                probes.Clear();
                answered.Clear();
                serverHello = null;
                serverReport = null;
                serverStatus = "";
            }

            hinted = false;
            ReportUpload.Clear();
        }
    }
}
