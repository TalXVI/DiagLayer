using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DiagLayer
{
    internal enum Severity
    {
        Info,
        Warning,
        Problem,
    }

    // Writes the TSV event log and keeps a ring buffer in memory for /dl_report.
    // Never let anything in here throw back into game hooks.
    internal static class ChestDiagnostics
    {
        internal sealed class Finding
        {
            internal DateTime Utc;
            internal Severity Severity;
            internal string Kind = "";
            internal string Line = "";
            internal string Extra = "";
            internal string[] Context = [];
        }

        internal sealed class Marker
        {
            internal DateTime Utc;
            internal string Who = "";
            internal string Note = "";
            internal string[] Context = [];
            internal string[] Activity = [];
        }

        // TSV column order (header comes straight from this enum)
        private enum Column
        {
            Utc,
            Session,
            Role,
            Severity,
            Event,
            Operation,
            Chest,
            Peer,
            Owner,
            DataRevision,
            LoadedRevision,
            LocalUse,
            ReplicatedUse,
            Stacks,
            FreeSlots,
            Items,
            Payload,
            Details,
        }

        private static readonly string Header = TsvColumns.Header<Column>();
        private static readonly int ColumnCount = Enum.GetNames(typeof(Column)).Length;
        private const string EventPrefix = "DiagLayer-events-";

        // Keep item movement events around longer - players never notice stuff vanished until 5 minutes later
        private static readonly HashSet<string> ActivityKinds = new HashSet<string>(StringComparer.Ordinal)
        {
            "operation-end",
            "operation-settled",
            "player-items",
            "craft-result",
            "craft-exception",
            "craft-handoff-cancelled",
            "craft-output-without-consumption",
            "craft-consumed-without-output",
        };

        // The full report shows this many, keeping more than that is pointless
        internal const int RecentLimit = 60;
        internal const int ActivityMinutes = 20;
        internal const int ContextSeconds = 90;
        private const int MarkerActivity = 40;
        private const int ChestHistory = 12;
        private const int FindingLimit = 80;
        internal const int KeptEarlyFindings = 10;
        private const int MarkerLimit = 30;
        private const int SessionsRetained = 20;
        private const int PartsPerSession = 16;
        private static readonly object gate = new object();
        private static readonly Queue<(DateTime Utc, string Line)> recent = new Queue<(DateTime, string)>();
        private static readonly Queue<(DateTime Utc, string Line)> activity = new Queue<(DateTime, string)>();
        private static readonly Dictionary<ZDOID, Queue<string>> histories = [];
        private static readonly List<Finding> findings = [];
        private static readonly List<Marker> markers = [];
        private static readonly Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly HashSet<string> reportedFailures = new HashSet<string>(StringComparer.Ordinal);
        private static string? writeError;
        private static StreamWriter? writer;
        private static long limit;
        private static int part;
        private static int problems;
        private static int warnings;
        private static bool writeFailed;

        [ThreadStatic]
        private static bool recording;

        private readonly struct ChestState
        {
            internal readonly Container? Chest;
            internal readonly ZDO? Zdo;
            internal readonly ZDOID? Id;
            internal readonly Inventory? Inventory;
            internal readonly long Peer;
            internal readonly long Owner;

            internal ChestState(Container? chest)
            {
                Chest = chest;
                Zdo = ContainerTracker.LiveZdo(chest);
                Id = ContainerTracker.IdOf(chest);
                // Ref check on purpose, even a destroyed chest still has its managed Inventory
                Inventory = ReferenceEquals(chest, null) ? null : chest.GetInventory();
                Peer = ZDOMan.instance == null ? 0 : ZDOMan.GetSessionID();
                Owner = Zdo?.GetOwner() ?? 0;
            }
        }

        internal sealed class SessionSnapshot
        {
            internal required Finding[] Findings { get; init; }
            internal required int Problems { get; init; }
            internal required int Warnings { get; init; }
            internal required int Dropped { get; init; }
            internal required Marker[] Markers { get; init; }
            internal required string[] Recent { get; init; }
            internal required string[] Activity { get; init; }
            internal required KeyValuePair<string, int>[] Counts { get; init; }
            internal required string[] Failures { get; init; }
        }

        internal static string Operation = "";
        internal static bool Enabled => Directory != null;
        internal static bool Recording => recording;
        internal static string? Directory { get; private set; }
        internal static string Role { get; private set; } = "client";
        internal static int Version { get; private set; }

        // Event file names are built from these two, so each Configure gets its own pair
        internal static string Session { get; private set; } = "";
        internal static DateTime Started { get; private set; }

        internal static void Configure(string path, bool server, long maxBytes)
        {
            Disable();
            Role = server ? "server" : "client";

            try
            {
                if (!Path.IsPathRooted(path))
                    throw new ArgumentException("Use an absolute diagnostics directory.", nameof(path));

                Directory = Path.GetFullPath(path);
            }
            catch (Exception error)
                when (error is ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                DiagLog.Error("DiagLayer disabled because the configured directory is invalid: " + error);
                return;
            }

            Session = Guid.NewGuid().ToString("N").Substring(0, 12);
            Started = DateTime.UtcNow;
            limit = maxBytes;
            part = 0;
            writeFailed = false;
            Record("session-start", null, "version=" + Plugin.Version + ";role=" + Role);
            DiagLog.Info(
                "DiagLayer: logs and reports in " + Directory + ". Type /dl_report in chat to collect a report."
            );
        }

        internal static void Record(
            string kind,
            Container? chest,
            string details = "",
            Severity severity = Severity.Info,
            string extra = "",
            string? items = null // Skips re-summarizing items if the caller already did it
        ) => Record(kind, Operation, () => new ChestState(chest), details, severity, extra, items);

        // Safe from background threads (like BepInEx log listeners), doesn't touch Unity objects
        internal static void RecordText(string kind, string details) =>
            Record(kind, "", null, details, Severity.Info, "", null);

        private static void Record(
            string kind,
            string operation,
            Func<ChestState>? capture,
            string details,
            Severity severity,
            string extra,
            string? summarized
        )
        {
            if (!Enabled || recording)
                return;

            Exception? failure = null;
            string? notice = null;
            recording = true;

            try
            {
                ChestState? state = capture?.Invoke();
                string items = summarized ?? (state?.Inventory is { } inventory ? Items(inventory) : "");
                DateTime now = DateTime.UtcNow;
                string[] fields = Row(now, kind, severity, operation, details, extra, state, items);
                string line = Line(now, kind, severity, operation, details, state, items);

                lock (gate)
                {
                    Store(now, kind, severity, state?.Id, line, extra, fields);
                    notice = writeError;
                    writeError = null;
                }
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                recording = false;
            }

            if (notice != null)
                DiagLog.Error(notice);

            if (failure != null)
                ReportFailure(kind, failure);
        }

        // Container starts at uint.MaxValue before first load
        private static string LoadedOf(Container? chest)
        {
            if (ReferenceEquals(chest, null))
                return "";

            uint revision = ContainerTracker.LoadedRevision(chest);
            return revision == uint.MaxValue ? "none" : revision.ToString(CultureInfo.InvariantCulture);
        }

        private static string InUse(Container? chest)
        {
            if (ReferenceEquals(chest, null))
                return "";

            return chest.IsInUse() ? "1" : "0";
        }

        private static string OwnerOf(long owner, long peer)
        {
            if (owner == 0)
                return "none";

            return owner == peer ? "self" : owner.ToString(CultureInfo.InvariantCulture);
        }

        private static string[] Row(
            DateTime now,
            string kind,
            Severity severity,
            string operation,
            string details,
            string extra,
            ChestState? state,
            string items
        )
        {
            string[] row = Enumerable.Repeat("", ColumnCount).ToArray();
            row[(int)Column.Utc] = now.ToString("O", CultureInfo.InvariantCulture);
            row[(int)Column.Session] = Session;
            row[(int)Column.Role] = Role;
            row[(int)Column.Severity] = severity.ToString();
            row[(int)Column.Event] = kind;
            row[(int)Column.Operation] = operation;
            row[(int)Column.Details] = details + (extra.Length == 0 ? "" : " | " + extra);

            if (state is { } chest)
                FillChestColumns(row, chest, items);

            return row;
        }

        private static void FillChestColumns(string[] row, ChestState state, string items)
        {
            row[(int)Column.Chest] = state.Id?.ToString() ?? "";
            row[(int)Column.Peer] = state.Peer.ToString(CultureInfo.InvariantCulture);
            row[(int)Column.Owner] = state.Zdo == null ? "" : state.Owner.ToString(CultureInfo.InvariantCulture);
            row[(int)Column.DataRevision] = state.Zdo?.DataRevision.ToString(CultureInfo.InvariantCulture) ?? "";
            row[(int)Column.LoadedRevision] = LoadedOf(state.Chest);
            row[(int)Column.LocalUse] = InUse(state.Chest);
            row[(int)Column.ReplicatedUse] =
                state.Zdo == null ? "" : state.Zdo.GetInt(ZDOVars.s_inUse).ToString(CultureInfo.InvariantCulture);
            row[(int)Column.Stacks] = state.Inventory?.NrOfItems().ToString(CultureInfo.InvariantCulture) ?? "";
            row[(int)Column.FreeSlots] =
                state.Inventory == null
                    ? ""
                    : Math.Max(0, state.Inventory.GetEmptySlots()).ToString(CultureInfo.InvariantCulture);
            row[(int)Column.Items] = items;
            row[(int)Column.Payload] = state.Zdo == null ? "" : ContainerTracker.PayloadHash(state.Zdo);
        }

        private static string Line(
            DateTime now,
            string kind,
            Severity severity,
            string operation,
            string details,
            ChestState? state,
            string items
        )
        {
            var line = new StringBuilder();
            line.Append(now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(' ');

            if (severity != Severity.Info)
                line.Append(severity == Severity.Problem ? "PROBLEM " : "WARNING ");

            line.Append(kind);

            if (operation.Length > 0)
                line.Append(" [").Append(operation).Append(']');

            if (state is { } chest)
                AppendChest(line, chest, items);

            if (details.Length > 0)
                line.Append(" | ").Append(Clip(details, 400));

            return line.ToString();
        }

        private static void AppendChest(StringBuilder line, ChestState state, string items)
        {
            if (state.Id != null)
                line.Append(" chest=").Append(state.Id.Value);

            AppendZdo(line, state);

            if (state.Inventory != null)
                line.Append(" items=").Append(Clip(items.Length == 0 ? "empty" : items, 200));
        }

        private static void AppendZdo(StringBuilder line, ChestState state)
        {
            if (state.Zdo == null)
            {
                if (state.Id != null)
                    line.Append(" (unloaded)");

                return;
            }

            line.Append(" owner=")
                .Append(OwnerOf(state.Owner, state.Peer))
                .Append(" rev=")
                .Append(state.Zdo.DataRevision)
                .Append('/')
                .Append(LoadedOf(state.Chest))
                .Append(" use=")
                .Append(InUse(state.Chest))
                .Append('/')
                .Append(state.Zdo.GetInt(ZDOVars.s_inUse).ToString(CultureInfo.InvariantCulture))
                .Append(" payload=")
                .Append(ContainerTracker.PayloadHash(state.Zdo));
        }

        internal static void Mark(string who, string note)
        {
            Record("player-marker", null, "player=" + who + ";note=" + note);

            lock (gate)
            {
                DateTime now = DateTime.UtcNow;

                markers.Add(
                    new Marker
                    {
                        Utc = now,
                        Who = who,
                        Note = note,
                        Context = Tail(recent.Where(entry => (now - entry.Utc).TotalSeconds <= ContextSeconds), 30),
                        Activity = Tail(
                            activity.Where(entry => (now - entry.Utc).TotalMinutes <= ActivityMinutes),
                            MarkerActivity
                        ),
                    }
                );

                if (markers.Count > MarkerLimit)
                    markers.RemoveAt(0);

                Version++;
            }
        }

        private static void Store(
            DateTime now,
            string kind,
            Severity severity,
            ZDOID? id,
            string line,
            string extra,
            string[] fields
        )
        {
            counts[kind] = counts.TryGetValue(kind, out int count) ? count + 1 : 1;
            string[] context = RecordHistory(id, severity, line);
            RecordRecent(now, kind, line);
            RecordFinding(now, kind, severity, line, extra, context);
            Version++;
            Write(fields);
        }

        private static string[] RecordHistory(ZDOID? id, Severity severity, string line)
        {
            if (id != null)
            {
                if (!histories.TryGetValue(id.Value, out Queue<string> history))
                {
                    if (histories.Count > 2048)
                        histories.Clear();

                    histories[id.Value] = history = new Queue<string>();
                }

                string[] context = severity != Severity.Info ? history.ToArray() : [];
                history.Enqueue(line);

                if (history.Count > ChestHistory)
                    history.Dequeue();

                return context;
            }

            if (severity == Severity.Info)
                return [];

            return Tail(recent, 8);
        }

        private static void RecordRecent(DateTime now, string kind, string line)
        {
            recent.Enqueue((now, line));

            if (recent.Count > RecentLimit)
                recent.Dequeue();

            if (!ActivityKinds.Contains(kind))
                return;

            activity.Enqueue((now, line));

            if (activity.Count > RecentLimit)
                activity.Dequeue();
        }

        private static void RecordFinding(
            DateTime now,
            string kind,
            Severity severity,
            string line,
            string extra,
            string[] context
        )
        {
            if (severity == Severity.Info)
                return;

            if (severity == Severity.Problem)
                problems++;
            else
                warnings++;

            findings.Add(
                new Finding
                {
                    Utc = now,
                    Severity = severity,
                    Kind = kind,
                    Line = line,
                    Extra = extra,
                    Context = context,
                }
            );

            if (findings.Count > FindingLimit)
                findings.RemoveAt(KeptEarlyFindings);
        }

        private static void Write(string[] fields)
        {
            if (writeFailed || Directory is not { } folder)
                return;

            try
            {
                string text = string.Join("\t", fields.Select(Escape)) + "\n";
                StreamWriter? open = writer;
                if (open == null || open.BaseStream.Position + Encoding.UTF8.GetByteCount(text) > limit)
                    open = Rotate(folder);

                open.Write(text);
                open.Flush();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Keep recording in memory even if disk writes die
                writeFailed = true;
                Close();
                reportedFailures.Add("event log: " + error.Message);
                writeError = "DiagLayer stopped writing the event log; reports still work from memory. " + error;
            }
        }

        // True the first time this kind fails, later ones stay quiet
        private static bool ReportFailure(string kind, Exception failure)
        {
            lock (gate)
            {
                if (!reportedFailures.Add(kind))
                    return false;
            }

            DiagLog.Error("DiagLayer could not record '" + kind + "'; gameplay continues. " + failure);
            return true;
        }

        // Called from hook catch blocks so a broken per-frame hook doesn't spam logs or crash the game
        internal static void Fault(string hook, Exception error)
        {
            if (ReportFailure(hook, error))
                RecordText("diagnostics-hook-error", hook + ": " + error);
        }

        // For hooks that only make one call. The ones with early returns keep their own try block,
        // a lambda would get allocated before the return.
        internal static void Guarded(string hook, Action record)
        {
            try
            {
                record();
            }
            catch (Exception error)
            {
                Fault(hook, error);
            }
        }

        internal static SessionSnapshot Snapshot(int recentLines)
        {
            lock (gate)
            {
                return new SessionSnapshot
                {
                    Findings = findings.ToArray(),
                    Problems = problems,
                    Warnings = warnings,
                    Dropped = problems + warnings - findings.Count,
                    Markers = markers.ToArray(),
                    Recent = Tail(recent, recentLines),
                    Activity = Tail(activity, recentLines),
                    Counts = counts
                        .OrderByDescending(entry => entry.Value)
                        .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                        .ToArray(),
                    Failures = reportedFailures.ToArray(),
                };
            }
        }

        internal static string[] RecentLines(int count)
        {
            lock (gate)
                return Tail(recent, count);
        }

        private static string[] Tail(IEnumerable<(DateTime Utc, string Line)> lines, int count) =>
            lines.Reverse().Take(count).Reverse().Select(entry => entry.Line).ToArray();

        internal static string Items(Inventory inventory) =>
            string.Join(
                ";",
                Counts(new[] { inventory })
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => entry.Key + "=" + entry.Value)
            );

        internal static Dictionary<string, int> Counts(IEnumerable<Inventory> inventories)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (Inventory inventory in inventories)
            {
                foreach (ItemDrop.ItemData item in inventory.GetAllItems())
                {
                    if (item?.m_shared == null)
                        continue;

                    string key = item.m_shared.m_name + ":q" + item.m_quality + ":w" + item.m_worldLevel;
                    result[key] = (result.TryGetValue(key, out int count) ? count : 0) + item.m_stack;
                }
            }

            return result;
        }

        internal static Dictionary<string, int> Delta(Dictionary<string, int> before, Dictionary<string, int> after)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string key in before.Keys.Union(after.Keys))
            {
                int change = (after.TryGetValue(key, out int a) ? a : 0) - (before.TryGetValue(key, out int b) ? b : 0);
                if (change != 0)
                    result[key] = change;
            }

            return result;
        }

        internal static string Format(Dictionary<string, int> delta) =>
            delta.Count == 0
                ? "none"
                : string.Join(
                    ";",
                    delta
                        .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                        .Select(entry => entry.Key + "=" + (entry.Value > 0 ? "+" : "") + entry.Value)
                );

        // Leaves out itself and the hook that called it
        internal static string Stack(int frames)
        {
            var trace = new System.Diagnostics.StackTrace(2, false);
            return string.Join(
                " < ",
                trace
                    .GetFrames()
                    ?.Select(frame => frame.GetMethod())
                    .OfType<System.Reflection.MethodBase>()
                    .Select(method => (method.DeclaringType?.FullName ?? "?") + "." + method.Name)
                    .Take(frames)
                    ?? []
            );
        }

        private static string Clip(string value, int length) =>
            value.Length <= length ? value : value.Substring(0, length) + "...";

        private static string Escape(string value) =>
            value.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");

        private static StreamWriter Rotate(string directoryPath)
        {
            Close();
            System.IO.Directory.CreateDirectory(directoryPath);
            writer = new StreamWriter(
                new FileStream(
                    Path.Combine(directoryPath, EventFile(++part)),
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.ReadWrite
                ),
                new UTF8Encoding(false)
            );

            string header =
                "# DiagLayer "
                + Plugin.Version
                + " "
                + Role
                + " session "
                + Session
                + " started "
                + Started.ToString("O", CultureInfo.InvariantCulture)
                + " part "
                + part
                + "\n"
                + Header
                + "\n";

            writer.Write(header);
            FileInfo[] files = new DirectoryInfo(directoryPath).GetFiles(EventStem + "*.tsv");
            // Keep newest sessions, and for the current session
            // always keep part 001 (has startup info) plus the newest parts
            foreach (
                IGrouping<string, FileInfo>? session in files
                    .GroupBy(file => SessionOf(file.Name))
                    .OrderByDescending(group => group.Max(file => file.LastWriteTimeUtc))
                    .Where(group => group.Key != Session)
                    .Skip(SessionsRetained - 1)
            )
            {
                foreach (FileInfo old in session)
                    DiagFiles.Delete(old);
            }

            foreach (
                FileInfo old in files
                    .Where(file => SessionOf(file.Name) == Session)
                    .OrderByDescending(file => PartOf(file.Name))
                    .Skip(PartsPerSession)
                    .Where(file => PartOf(file.Name) != 1)
            )
            {
                DiagFiles.Delete(old);
            }

            return writer;
        }

        private static string EventStem => EventPrefix + Role + "-";

        private static string EventFile(int number) =>
            EventStem
            + Started.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture)
            + "-"
            + Session
            + "-"
            + number.ToString("D3", CultureInfo.InvariantCulture)
            + ".tsv";

        // Compare these as numbers, 1000 sorts before 999 as text
        private static int PartOf(string file)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            string number = name.Substring(name.LastIndexOf('-') + 1);
            return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0;
        }

        private static string SessionOf(string file)
        {
            string[] parts = Path.GetFileNameWithoutExtension(file).Split('-');
            return parts[parts.Length - 2];
        }

        internal static void Close()
        {
            StreamWriter? closing = writer;
            writer = null;

            try
            {
                closing?.Dispose();
            }
            catch (IOException error)
            {
                DiagLog.Error("DiagLayer could not finish closing the event log: " + error);
            }
        }

        internal static void Disable()
        {
            lock (gate)
            {
                Close();
                Directory = null;
            }
        }
    }
}
