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
using HarmonyLib;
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

        // All of these go straight over the peer's own ZRpc, see ReportUpload for why
        private const string HelloRpc = "DiagLayer.ServerHello.v2";
        private const string RequestRpc = "DiagLayer.ReportRequest.v2";
        private const string ReplyRpc = "DiagLayer.ReportReply.v2";
        private const int HelloLimit = 16 * 1024;
        private const int ReplyLimit = 96 * 1024;
        private const float RequestInterval = 10f;
        private const float ReplySeconds = 10f;
        private const float AutosaveSeconds = 300f;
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
            Recent = ChestDiagnostics.RecentLimit,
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
            "com.maxsch.valheim.MultiUserChest",
            "goldenrevolver.quick_stack_store",
            "Azumatt.AzuCraftyBoxes",
            "Azumatt.AzuAntiArthriticCrafting",
            "akuichi.ReforgedPotential",
            "MidnightsFX.ImpactfulSkills",
            "dev.ontrigger.vpo",
            "MidnightsFX.ValheimCommunityPatch",
            "akoozie.valheimtune",
            "xtav1m.BetterMap",
            "advize.CartographySkill",
            "odinplus.TeleportEverything",
            "ru.ivest.steadyframe",
            "ru.ivest.farlands",
        ];

        private static readonly object gate = new object();
        private static readonly List<string> startup = [];

        private static readonly Dictionary<string, Error> errors = new Dictionary<string, Error>(
            StringComparer.Ordinal
        );

        private static readonly Dictionary<long, float> answered = [];
        private static int droppedErrors;
        private static int writtenVersion = -1;
        private static string? serverHello;
        private static long request;
        private static bool collecting;
        private static string? serverReport;
        private static string serverStatus = "";
        private static float nextAutoWrite = AutosaveSeconds;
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

        private static readonly Listener listener = new Listener();

        private sealed class Listener : ILogListener
        {
            public void LogEvent(object sender, LogEventArgs eventArgs) =>
                Capture(eventArgs.Source?.SourceName ?? "", eventArgs.Level, eventArgs.Data?.ToString() ?? "");

            public void Dispose() { }
        }

        internal static void Listen() => BepInEx.Logging.Logger.Listeners.Add(listener);

        internal static void StopListening() => BepInEx.Logging.Logger.Listeners.Remove(listener);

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

        private static Terminal.ConsoleCommand[] commands = [];

        internal static void RegisterCommands()
        {
            var report = new Terminal.ConsoleCommand(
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

            var mark = new Terminal.ConsoleCommand(
                "dl_mark",
                "DiagLayer: mark a problem now and send it to the server operator, "
                    + "for example: dl_mark chest showed old items",
                args => MarkCommand(args.Context, string.Join(" ", args.Args.Skip(1)))
            );

            commands = [report, mark];
        }

        // Nothing may still point at this plugin once it's gone. The game has no way to take a command back out,
        // so go through its table.
        internal static void Unregister()
        {
            if (
                AccessTools.Field(typeof(Terminal), "commands")?.GetValue(null)
                is Dictionary<string, Terminal.ConsoleCommand> table
            )
            {
                foreach (Terminal.ConsoleCommand command in commands)
                {
                    if (table.TryGetValue(command.Command, out Terminal.ConsoleCommand current) && current == command)
                        table.Remove(command.Command);
                }
            }

            commands = [];

            if (ZNet.instance == null)
                return;

            foreach (ZNetPeer peer in ZNet.instance.GetPeers())
            {
                peer.m_rpc.Unregister(HelloRpc);
                peer.m_rpc.Unregister(RequestRpc);
                peer.m_rpc.Unregister(ReplyRpc);
                ReportUpload.Unregister(peer.m_rpc);
            }
        }

        // Runs before any peer connects, on both client and server
        internal static void GameStarted()
        {
            answered.Clear();
            serverHello = null;

            ReportUpload.WorldStarted();
            ChestDiagnostics.Record("world-start", null, Environment(compact: true));
        }

        internal static void LocalPlayerSpawned()
        {
            if (ReportUpload.ServerAccepts)
                HintPrevious();

            // Don't wait five minutes for the first autosave, plenty of crashes happen right after loading in
            SaveLatest(clean: false);
        }

        internal static void Connected(ZNetPeer server)
        {
            server.m_rpc.Register<ZPackage>(HelloRpc, ReceiveHello);
            server.m_rpc.Register<ZPackage>(ReplyRpc, ReceiveReply);
        }

        // The server says hello, the client never does. Nothing leaves a client until its player types a command.
        internal static void PeerAdded(ZNetPeer peer)
        {
            peer.m_rpc.Register<ZPackage>(RequestRpc, ReceiveRequest);
            var hello = new ZPackage();
            ReportUpload.WriteText(hello, CompatBridge.PatchOutcomes());
            hello.Write(ReportUpload.Accepting);
            peer.m_rpc.Invoke(HelloRpc, hello);
        }

        private static void ReceiveHello(ZRpc rpc, ZPackage packet)
        {
            try
            {
                string patches = ReportUpload.Clean(ReportUpload.ReadText(packet, HelloLimit));
                bool accepts = packet.ReadBool();
                serverHello = patches;
                ReportUpload.ServerAccepts = accepts;
                ChestDiagnostics.Record("server-hello", null, "accepts_reports=" + accepts + ";" + patches);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ReceiveHello", error);
            }
        }

        internal static void PeerDisconnecting(ZNetPeer peer)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer())
                return;

            ChestDiagnostics.Record(
                "peer-disconnected",
                null,
                "peer=" + peer.m_uid + ";player=" + ReportUpload.NameOf(peer)
            );

            answered.Remove(peer.m_uid);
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
            string latest = ReportPath(LatestSuffix);
            string previous = ReportPath(PreviousSuffix);
            string sent = ReportPath(SentSuffix);
            try
            {
                if (!File.Exists(latest))
                    return;

                DiagFiles.Replace(latest, previous);
                DiagFiles.Delete(new FileInfo(sent));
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

        internal static (string Text, long World, bool Clean, bool Sent)? Previous()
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
                    // No footer means the write got cut off. Count it as clean so we don't nag people to upload half a report
                    return footer.Success
                        ? (
                            text,
                            long.Parse(footer.Groups[2].Value, CultureInfo.InvariantCulture),
                            footer.Groups[3].Value == "yes",
                            sent
                        )
                        : (text, 0L, true, sent);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException)
                {
                    return null;
                }
            }

            return null;
        }

        internal static void MarkPreviousSent()
        {
            string path = ReportPath(PreviousSuffix);
            try
            {
                if (File.Exists(path))
                    DiagFiles.Replace(path, ReportPath(SentSuffix));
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

            (string Text, long World, bool Clean, bool Sent)? previous = Previous();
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

            (string Text, long World, bool Clean, bool Sent)? previous = Previous();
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
            ReportUpload.Submit(context, ReportUpload.KindLast, "", _ => text, null, ZDOID.None, previous: true);
        }

        // Run once at startup and throw away the output so the first /dl_report doesn't hitch mid-game
        internal static void Prewarm() =>
            ChestDiagnostics.Guarded("DiagnosticReport.Prewarm", () => Build(Full, includeServer: false));

        // Periodic autosave so a crash still leaves something recent on disk
        internal static void Tick()
        {
            if (!ChestDiagnostics.Enabled)
                return;

            ReportUpload.Tick();
            ChestDiagnostics.Guarded("ItemLedger.Tick", ItemLedger.Tick);

            if (Time.realtimeSinceStartup < nextAutoWrite)
                return;

            nextAutoWrite = Time.realtimeSinceStartup + AutosaveSeconds;

            if (ChestDiagnostics.Version == writtenVersion)
                return;

            writtenVersion = ChestDiagnostics.Version;
            // In menu / no world loaded, nothing to recover on crash
            SaveLatest(clean: ZNet.instance == null);
        }

        private static void MarkCommand(Terminal context, string note)
        {
            if (note.Trim().Length == 0)
                note = "(no note)";

            string who = Player.m_localPlayer != null ? Player.m_localPlayer.GetPlayerName() : "local";
            ChestDiagnostics.Mark(who, note);

            context.AddString("DiagLayer: marked \"" + note + "\". Reproduce if you can, then type /dl_report.");
            ReportUpload.Submit(
                context,
                ReportUpload.KindMarker,
                note,
                compact => Snapshot(compact, null),
                null,
                ZDOID.None
            );
            // The game might not survive whatever they just marked
            SaveLatest(clean: false);
        }

        private static void Collect(Terminal context)
        {
            if (!ChestDiagnostics.Enabled)
            {
                context.AddString("DiagLayer is disabled in its config.");
                return;
            }

            if (collecting)
            {
                context.AddString(
                    "DiagLayer: still waiting for the server's half of the last report. Try again in a few seconds."
                );
                return;
            }

            string[]? probe = Probe(out Vector3? at, out ZDOID target);
            ReportUpload.Submit(context, ReportUpload.KindReport, "", compact => Snapshot(compact, probe), at, target);
            ZNetPeer? server = ZNet.instance == null ? null : ZNet.instance.GetServerPeer();

            if (server != null)
            {
                RequestServer(context, server.m_rpc, at, target, probe);
                return;
            }

            serverReport = null;
            serverStatus = "not in a world";
            Deliver(context, probe);
        }

        private static string[]? Probe(out Vector3? at, out ZDOID target)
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
            return WorldProbe.Capture(point, target);
        }

        private static void RequestServer(Terminal context, ZRpc server, Vector3? at, ZDOID target, string[]? probe)
        {
            request = DateTime.UtcNow.Ticks;
            serverReport = null;
            serverStatus = "no reply within " + (int)ReplySeconds + " seconds";
            var packet = new ZPackage();
            packet.Write(request);
            ReportUpload.WritePoint(packet, at, target);
            server.Invoke(RequestRpc, packet);
            context.AddString("DiagLayer: collecting the server's report...");
            collecting = true;
            Plugin.Instance!.StartCoroutine(Finish(context, probe));
        }

        private static IEnumerator Finish(Terminal context, string[]? probe)
        {
            float until = Time.realtimeSinceStartup + ReplySeconds;
            while (Time.realtimeSinceStartup < until)
            {
                if (serverReport != null)
                    break;

                yield return null;
            }

            collecting = false;
            Deliver(context, probe);
        }

        private static void Deliver(Terminal context, string[]? probe)
        {
            string text = Build(Full, includeServer: !Hosting, probe);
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

        private static void ReceiveRequest(ZRpc rpc, ZPackage packet)
        {
            try
            {
                if (ReportUpload.Sender(rpc) is not { } peer)
                    return;

                long id = packet.ReadLong();
                Vector3? point = ReportUpload.ReadPoint(packet, out ZDOID looked);
                AnswerRequest(peer, id, point, looked);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ReceiveRequest", error);
            }
        }

        private static void AnswerRequest(ZNetPeer peer, long id, Vector3? point, ZDOID looked)
        {
            if (Throttled(peer.m_uid))
            {
                ChestDiagnostics.Record("report-request", null, "peer=" + peer.m_uid + ";throttled=true");
                Reply(
                    peer,
                    id,
                    false,
                    "the server built a report for you less than "
                        + RequestInterval
                        + " seconds ago. Run the command again in a few seconds."
                );
                return;
            }

            bool allowed =
                ServerAccess == Access.Everyone
                || (ServerAccess == Access.Admins && ZNet.instance.IsAdmin(peer.m_socket.GetHostName()));

            ChestDiagnostics.Record(
                "report-request",
                null,
                "peer="
                    + peer.m_uid
                    + ";player="
                    + ReportUpload.NameOf(peer)
                    + ";allowed="
                    + allowed
                    + ";access="
                    + ServerAccess
            );

            // Don't build or save anything for a refused player. Only so many reports are kept, and someone
            // repeating the command would push the real ones out.
            if (!allowed)
            {
                Reply(
                    peer,
                    id,
                    false,
                    "The server only sends reports to "
                        + (ServerAccess == Access.Admins ? "admins (adminlist.txt)" : "nobody")
                        + ". Change `Server report access` in the server's "
                        + "BepInEx/config/DiagLayer.cfg to allow this, then restart the server."
                );
                return;
            }

            string[]? probe = point != null ? WorldProbe.Capture(point.Value, looked) : null;
            string text = Build(Full, includeServer: false, probe);
            Save(text, "requested");

            // The operator's copy above stays whole. This one leaves the machine, so it gets what uploads get.
            text = ReportUpload.Redact(text);
            if (Encoding.UTF8.GetByteCount(text) > ReplyLimit)
                text = ReportUpload.Redact(Build(Compact, includeServer: false, probe));

            // A char is three bytes at worst
            if (Encoding.UTF8.GetByteCount(text) > ReplyLimit)
                text = text.Substring(0, ReplyLimit / 3 - 64) + "\n\n(truncated to fit the network limit)\n";

            Reply(peer, id, true, text);
        }

        private static bool Throttled(long uid)
        {
            float now = Time.realtimeSinceStartup;

            if (answered.TryGetValue(uid, out float last) && now - last < RequestInterval)
                return true;

            answered[uid] = now;
            return false;
        }

        private static void Reply(ZNetPeer peer, long id, bool allowed, string text)
        {
            var reply = new ZPackage();
            reply.Write(id);
            reply.Write(allowed);
            ReportUpload.WriteText(reply, text);
            peer.m_rpc.Invoke(ReplyRpc, reply);
        }

        private static void ReceiveReply(ZRpc rpc, ZPackage packet)
        {
            try
            {
                long id = packet.ReadLong();
                bool allowed = packet.ReadBool();
                string text = ReportUpload.ReadText(packet, ReplyLimit);
                StoreReply(id, allowed, text);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ReceiveReply", error);
            }
        }

        // Ignore stale replies
        private static void StoreReply(long id, bool allowed, string text)
        {
            if (id != request)
                return;

            serverReport = allowed ? text : "";
            if (!allowed)
                serverStatus = "refused: " + text;
        }

        // True for a player hosting from the game too, where Role still says client
        private static bool Hosting => ZNet.instance != null && ZNet.instance.IsServer();
        private static string ReportDirectory => Path.Combine(ChestDiagnostics.Directory ?? ".", "reports");

        private static bool IsPinned(string fileName) =>
            Array.Exists(Pinned, suffix => fileName.EndsWith("-" + suffix + ".md", StringComparison.Ordinal));

        private static string? Save(string text, string kind)
        {
            if (ChestDiagnostics.Directory == null)
                return null;

            try
            {
                Directory.CreateDirectory(ReportDirectory);

                (string stamp, string suffix) = ReportUpload.UniqueName(DateTime.UtcNow);
                string path = ReportPath(kind == LatestSuffix ? LatestSuffix : stamp + "-" + suffix + "-" + kind);
                DiagFiles.Write(path, text);

                foreach (
                    FileInfo old in new DirectoryInfo(ReportDirectory)
                        .GetFiles("DiagLayer-report-*.md")
                        .Where(file => !IsPinned(file.Name))
                        .OrderByDescending(file => file.LastWriteTimeUtc)
                        .Skip(ReportsRetained)
                )
                {
                    DiagFiles.Delete(old);
                }

                return path;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                DiagLog.Error("DiagLayer could not save a report: " + error);
                return null;
            }
        }

        internal static string Snapshot(bool compact, string[]? probe) =>
            Build(compact ? Compact : Full, includeServer: false, probe);

        private static string Build(Budget budget, bool includeServer, string[]? probe = null)
        {
            ChestDiagnostics.SessionSnapshot snapshot = ChestDiagnostics.Snapshot(budget.Recent);
            var b = new StringBuilder();
            string role = ChestDiagnostics.Role;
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
                        + "A chest shows current contents when both revisions match, or when it is open on the peer "
                        + "that owns it (`owner=self`, `use=1`). Finding blocks list "
                        + "that chest's earlier events, then the finding after `>`."
                )
                .AppendLine();
            Overview(b, snapshot);
            ProbeSection(b, probe);
            Markers(b, snapshot, budget);
            Findings(b, snapshot, budget);
            Errors(b, budget);

            if (Hosting)
                Peers(b);

            Activity(b, snapshot);
            Tail(b, snapshot);
            ServerReport(b, includeServer);
            return b.ToString();
        }

        private static void Overview(StringBuilder b, ChestDiagnostics.SessionSnapshot snapshot)
        {
            DateTime now = DateTime.UtcNow;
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

            if (ChestDiagnostics.Role == "client")
            {
                b.AppendLine(
                    "- Server: "
                        + (
                            Hosting
                                ? "this game hosts the world."
                                : serverHello
                                    ?? "no diagnostics reply this session (server diagnostics may be disabled)."
                        )
                );
            }

            b.AppendLine(
                "- Findings: "
                    + snapshot.Problems
                    + " problems, "
                    + snapshot.Warnings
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
                    b.AppendLine("Item movements in the " + ChestDiagnostics.ActivityMinutes + " minutes before:")
                        .AppendLine();
                    Block(b, marker.Activity.Skip(marker.Activity.Length - budget.Recent));
                    b.AppendLine("Events in the " + ChestDiagnostics.ContextSeconds + " seconds before:").AppendLine();
                }

                Block(b, marker.Context.Skip(marker.Context.Length - budget.Recent));
            }
        }

        private static void Findings(StringBuilder b, ChestDiagnostics.SessionSnapshot snapshot, Budget budget)
        {
            b.AppendLine("## Problems and warnings").AppendLine();

            if (snapshot.Findings.Length == 0)
                b.AppendLine("None recorded.").AppendLine();

            ChestDiagnostics.Finding[] shown = snapshot.Findings;
            if (shown.Length > budget.Findings)
            {
                // The first few are usually the cause, everything after them is fallout
                const int first = ChestDiagnostics.KeptEarlyFindings;
                int newest = budget.Findings - first;
                b.AppendLine(
                        "Showing the first "
                            + first
                            + " and the newest "
                            + newest
                            + " of "
                            + (shown.Length + snapshot.Dropped)
                            + "."
                    )
                    .AppendLine();
                shown = shown.Take(first).Concat(shown.Skip(shown.Length - newest)).ToArray();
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
                        .Context.Skip(finding.Context.Length - budget.Context)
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

            if (errorList.Length > budget.Errors)
            {
                b.AppendLine("Showing the newest " + budget.Errors + " of " + errorList.Length + ".").AppendLine();
            }

            foreach (Error error in errorList.Skip(errorList.Length - budget.Errors))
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

            foreach (ZNetPeer peer in ZNet.instance.GetPeers())
                b.AppendLine("- " + peer.m_uid + " " + ReportUpload.NameOf(peer));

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

            b.AppendLine("---").AppendLine();

            if (!string.IsNullOrEmpty(serverReport))
            {
                b.Append(serverReport);
            }
            else
            {
                b.AppendLine("# Server report unavailable")
                    .AppendLine()
                    .AppendLine(
                        "Status: "
                            + serverStatus
                            + ". The server writes `BepInEx/"
                            + Plugin.DefaultDiagnosticsFolder
                            + "/reports/"
                            + ReportName("server", LatestSuffix)
                            + "` (or `"
                            + ReportName("client", LatestSuffix)
                            + "` if a player hosts the world) every five minutes and on shutdown; "
                            + "attach that file instead."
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
                + Plugin.Version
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
    }
}
