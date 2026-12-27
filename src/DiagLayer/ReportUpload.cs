using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx;
using UnityEngine;

namespace DiagLayer
{
    // Pushes client reports to the server over direct peer ZRpc
    // NEVER use routed RPCs for this, IronGate apparently thought it would be a BRILLIANT idea to trust
    // whatever random fuckass sender ID is in the packet so anyone can spoof who sent it. WHY!?
    internal static class ReportUpload
    {
        private const string UploadRpc = "DiagLayer.ReportUpload.v1";
        private const string AckRpc = "DiagLayer.ReportAck.v1";
        internal const string KindMarker = "marker";
        internal const string KindReport = "report";
        internal const string KindLast = "last";
        private const int CompressedLimit = 64 * 1024;
        private const int TextLimit = 512 * 1024;
        private const int NoteLimit = 500;
        private const int NameLimit = 64;
        private const int RetainedDays = 30;
        private const int RetainedFiles = 200;
        private const int PerReporter = 20;
        private const long RetainedBytes = 100L * 1024 * 1024;
        private const int Format = 1;
        private const int Burst = 3;
        private const int LoggedRejections = 5;
        private const double RefillSeconds = 20;
        private const double AckSeconds = 15;
        private const string Index = "index.tsv";
        private const string StampFormat = "yyyyMMddTHHmmssfff";
        private const int SuffixLength = 4;

        // index.tsv column order
        private enum IndexColumn
        {
            ReceivedUtc,
            Reference,
            Kind,
            Player,
            PlatformId,
            Peer,
            File,
            Note,
        }

        // Filename parts joined with '-' (player/platformId get stripped to [A-Za-z0-9_]
        // so splitting on '-' is safe, and timestamp first means alphabetical = chronological)
        private enum NamePart
        {
            Stamp,
            Player,
            PlatformId,
            Suffix,
        }

        private static readonly string IndexHeader = TsvColumns.Header<IndexColumn>();
        private static readonly int NamePartCount = Enum.GetNames(typeof(NamePart)).Length;
        private static readonly string[] Kinds = [KindMarker, KindReport, KindLast];

        // One folder name. Windows user names can have spaces, so take everything up to the next slash and only
        // stop early on characters a user name can't contain. No slash after it means we can only trust one word.
        private const string FolderName =
            @"(?:[^\\/\[\]:;|=,+*?<>""\r\n]*[^\\/\[\]:;|=,+*?<>""\s](?=[\\/""])|[^\\/\s""'`<>|:;,]+)";

        private static readonly Regex UserFolder = new Regex(
            @"(?i)((?:[a-z]:)?[\\/]+(?:Users|home)[\\/]+)" + FolderName,
            RegexOptions.Compiled
        );

        private static readonly Regex Ipv4 = new Regex(
            @"(?<!\w|\d\.)(?:25[0-5]|2[0-4]\d|1?\d?\d)"
                + @"(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3}"
                + @"(?<port>:\d{1,5})?(?!\w|\.\d)",
            RegexOptions.Compiled
        );

        private static readonly Regex VersionBefore = new Regex(
            @"(?i)(?:\bver(?:sion)?\s*[=:]?\s*|\bplugin\s+\S+\s+|\bv)$",
            RegexOptions.Compiled
        );

        private static readonly Regex Ipv6 = new Regex(
            @"(?<![\w:])(?:(?:[0-9A-Fa-f]{1,4}:){7}[0-9A-Fa-f]{1,4}"
                + @"|(?:[0-9A-Fa-f]{1,4}:){1,7}:(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,5})?"
                + @"|::[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,6})(?![\w:])",
            RegexOptions.Compiled
        );

        private sealed class Pending
        {
            internal long Id;
            internal Terminal? Context;
            internal DateTime Until;
            internal bool Previous;
        }

        private sealed class Upload
        {
            internal long PlayerId;
            internal string Kind = "";
            internal string Note = "";
            internal string Name = "";
            internal string Text = "";
            internal DateTime ClientUtc;
            internal Vector3? Point;
            internal ZDOID Looked = ZDOID.None;
            internal int Compressed;
        }

        internal static bool Send = true;
        internal static bool Accept = true;
        private static readonly Dictionary<long, (double Tokens, DateTime At)> buckets = [];
        private static readonly Dictionary<long, int> rejections = [];
        private static Pending? pending;
        private static DateTime nextPrune;

        internal static bool Accepting => Accept && DiagnosticsPatch.Enabled && ChestDiagnostics.Enabled;

        internal static bool ServerAccepts { get; set; }

        internal static void Connected(ZNetPeer server) => server.m_rpc.Register<ZPackage>(AckRpc, ReceiveAck);

        internal static void PeerAdded(ZNetPeer peer)
        {
            if (Accepting)
                peer.m_rpc.Register<ZPackage>(UploadRpc, Receive);
        }

        internal static void Unregister(ZRpc rpc)
        {
            rpc.Unregister(UploadRpc);
            rpc.Unregister(AckRpc);
        }

        // Who is on the other end of this connection. The connection can't be faked, IDs in a packet can.
        internal static ZNetPeer? Sender(ZRpc rpc)
        {
            ZNetPeer? peer = ZNet.instance.GetPeers().Find(value => value.m_rpc == rpc);
            return peer != null && peer.IsReady() ? peer : null;
        }

        // Players pick their own name, don't let it add lines to a report
        internal static string NameOf(ZNetPeer? peer) => Clean(peer?.m_playerName ?? "");

        internal static void WorldStarted() => Clear();

        internal static void PeerGone(long uid)
        {
            buckets.Remove(uid);
            rejections.Remove(uid);
        }

        // build(true) asks for the compact budget if the full report is too big to send
        internal static void Submit(
            Terminal context,
            string kind,
            string note,
            Func<bool, string> build,
            Vector3? point,
            ZDOID looked,
            bool previous = false
        )
        {
            if (!Send || ZNet.instance == null || ZNet.instance.IsServer() || ZNet.instance.GetServerPeer() == null)
                return;

            if (!DiagnosticsPatch.Enabled)
            {
                context.AddString(
                    "DiagLayer: report uploads failed to start on this computer "
                        + "(see the BepInEx log), so the report stays here."
                );
                return;
            }

            if (!ServerAccepts)
            {
                context.AddString(
                    "DiagLayer: this server doesn't collect reports, so the report stays on this computer."
                );
                return;
            }

            if (pending != null)
            {
                context.AddString(
                    "DiagLayer: the server hasn't confirmed the previous report yet. Try again in a few seconds."
                );
                return;
            }

            (byte[] Body, int Length)? packed = Compress(Redact(build(false)));
            packed ??= Compress(Redact(build(true)));
            if (packed == null)
            {
                context.AddString("DiagLayer: report not sent to the server: it is larger than the upload limit.");
                return;
            }

            Player player = Player.m_localPlayer;
            long id = DateTime.UtcNow.Ticks;

            ZPackage package = Pack(
                id,
                kind,
                Redact(note),
                player != null ? player.GetPlayerName() : "",
                player != null ? player.GetPlayerID() : 0L,
                DateTime.UtcNow,
                point,
                looked,
                packed.Value.Body,
                packed.Value.Length
            );

            pending = new Pending
            {
                Id = id,
                Context = context,
                Until = DateTime.UtcNow.AddSeconds(AckSeconds),
                Previous = previous,
            };

            ZNet.instance.GetServerPeer().m_rpc.Invoke(UploadRpc, package);
            context.AddString(
                "DiagLayer: sending the report to the server (" + (packed.Value.Body.Length / 1024 + 1) + " KB)..."
            );
        }

        internal static ZPackage Pack(
            long id,
            string kind,
            string note,
            string name,
            long playerId,
            DateTime clientUtc,
            Vector3? point,
            ZDOID looked,
            byte[] body,
            int length
        )
        {
            var package = new ZPackage();
            package.Write(Format);
            package.Write(id);
            WriteText(package, kind);
            WriteText(package, Clip(note, NoteLimit));
            WriteText(package, Clip(name, NameLimit));
            package.Write(playerId);
            package.Write(clientUtc.Ticks);
            WritePoint(package, point, looked);
            package.Write(length);
            package.Write(body);
            return package;
        }

        internal static (byte[] Body, int Length)? Compress(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length is 0 or > TextLimit)
                return null;

            using var output = new MemoryStream();
            using (var zip = new GZipStream(output, CompressionMode.Compress))
                zip.Write(bytes, 0, bytes.Length);

            byte[] body = output.ToArray();
            return body.Length > CompressedLimit ? null : (body, bytes.Length);
        }

        private static void ReceiveAck(ZRpc rpc, ZPackage package)
        {
            try
            {
                if (package.ReadInt() != Format)
                    return;

                long id = package.ReadLong();
                bool saved = package.ReadBool();
                string message = ReadText(package, 1024);
                Pending? done = pending;
                if (done == null || done.Id != id)
                    return;

                pending = null;

                if (saved && done.Previous)
                    DiagnosticReport.MarkPreviousSent();

                Print(
                    done.Context,
                    saved
                        ? "DiagLayer: report saved on the server. Reference: " + message
                        : "DiagLayer: the server did not save the report: " + message
                );
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ReportUpload.ReceiveAck", error);
            }
        }

        internal static void Tick()
        {
            // Old reports have to go even if nobody ever sends another one
            if (DateTime.UtcNow >= nextPrune)
            {
                nextPrune = DateTime.UtcNow.AddDays(1);
                Prune(Directory());
            }

            if (pending == null || DateTime.UtcNow < pending.Until)
                return;

            Pending expired = pending;
            pending = null;
            Print(
                expired.Context,
                "DiagLayer: delivery unconfirmed. The server didn't confirm the report within "
                    + (int)AckSeconds
                    + " seconds. It may still have saved it."
            );
        }

        private static void Print(Terminal? context, string text)
        {
            if (context != null)
                context.AddString(text);
        }

        // Strip local usernames and IPs before uploading
        internal static string Redact(string text)
        {
            var roots = new List<(string Path, string Label)>();

            void Add(string? path, string label)
            {
                if (path != null && path.Trim().Length > 3)
                    roots.Add((path.TrimEnd('\\', '/'), label));
            }

            Add(ChestDiagnostics.Directory, "<diagnostics>");
            Add(Paths.BepInExRootPath, "<BepInEx>");
            Add(Paths.GameRootPath, "<game>");
            Add(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "<home>");

            foreach ((string path, string label) in roots.OrderByDescending(root => root.Path.Length))
            {
                string pattern = string.Join(
                    @"[\\/]+",
                    path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)
                );

                if (path.StartsWith("/", StringComparison.Ordinal))
                    pattern = "/" + pattern;

                // `Joe` is not the home folder of `Jo`, so only swap the folder itself and not a longer name
                text = Regex.Replace(
                    text,
                    pattern + "(" + FolderName + ")?",
                    match =>
                        !match.Groups[1].Success ? label
                        : label == "<home>" ? "<user>"
                        : match.Value,
                    RegexOptions.IgnoreCase
                );
            }

            text = UserFolder.Replace(text, match => match.Groups[1].Value + "<user>");
            // Don't nuke version numbers like 1.1.0.0 unless there's actually a port attached
            string source = text;
            text = Ipv4.Replace(
                source,
                match =>
                    match.Groups["port"].Success
                    || !VersionBefore.IsMatch(
                        source.Substring(Math.Max(0, match.Index - 24), Math.Min(24, match.Index))
                    )
                        ? "<address>"
                        : match.Value
            );
            return Ipv6.Replace(text, "<address>");
        }

        private static void Receive(ZRpc rpc, ZPackage package)
        {
            try
            {
                if (Accepting && Sender(rpc) is { } peer)
                    Process(rpc, peer, package);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("ReportUpload.Receive", error);
            }
        }

        private static void Process(ZRpc rpc, ZNetPeer peer, ZPackage package)
        {
            // Peek format + request id first so even a rejection ack references the right request
            long id = 0;
            if (package.Size() >= 12 && package.ReadInt() == Format)
                id = package.ReadLong();

            package.SetPos(0);
            string? error = Admit(peer.m_uid);
            if (error != null)
            {
                Refuse(rpc, peer, id, error);
                return;
            }

            Upload? upload = ReadReport(package, out error);
            if (upload == null)
            {
                Refuse(rpc, peer, id, error!);
                return;
            }

            string? reference = Store(peer, upload, out error);
            if (reference == null)
            {
                Refuse(rpc, peer, id, error!);
                return;
            }

            if (upload.Kind == KindMarker)
            {
                string reporter = NameOf(peer);
                ChestDiagnostics.Mark(
                    (reporter.Length == 0 ? "unknown" : reporter) + " (peer " + peer.m_uid + ")",
                    upload.Note.Length == 0 ? "(no note)" : upload.Note
                );
            }

            ChestDiagnostics.RecordText(
                "report-upload-saved",
                "peer=" + peer.m_uid + ";player=" + NameOf(peer) + ";kind=" + upload.Kind + ";reference=" + reference
            );
            Ack(rpc, id, true, reference);
        }

        private static Upload? ReadReport(ZPackage package, out string? error)
        {
            error = null;

            try
            {
                return Read(package);
            }
            catch (Exception invalid) when (invalid is FormatException or IOException or InvalidDataException)
            {
                error = "the report was malformed (" + invalid.Message + ")";
                return null;
            }
        }

        // Per-peer token bucket: small burst, then 1 per 20s
        private static string? Admit(long uid)
        {
            DateTime now = DateTime.UtcNow;

            double tokens = Burst;
            if (buckets.TryGetValue(uid, out (double Tokens, DateTime At) bucket))
                tokens = Math.Min(Burst, bucket.Tokens + (now - bucket.At).TotalSeconds / RefillSeconds);

            if (tokens < 1)
            {
                buckets[uid] = (tokens, now);
                return "too many reports in a short time; wait a minute and try again";
            }

            buckets[uid] = (tokens - 1, now);
            return null;
        }

        private static Upload Read(ZPackage package)
        {
            if (package.ReadInt() != Format)
                throw new FormatException("unsupported report format");

            _ = package.ReadLong();
            var upload = new Upload();
            upload.Kind = ReadText(package, 16);
            if (!Kinds.Contains(upload.Kind))
                throw new FormatException("unknown report kind");

            upload.Note = Clean(ReadText(package, NoteLimit * 4));
            upload.Name = Clean(ReadText(package, NameLimit * 4));
            upload.PlayerId = package.ReadLong();
            long ticks = package.ReadLong();
            if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                throw new FormatException("invalid client time");

            upload.ClientUtc = new DateTime(ticks, DateTimeKind.Utc);

            upload.Point = ReadPoint(package, out upload.Looked);
            int length = package.ReadInt();
            if (length is <= 0 or > TextLimit)
                throw new FormatException("declared size out of range");

            byte[] body = ReadBytes(package, CompressedLimit);
            upload.Compressed = body.Length;
            upload.Text = Encoding.UTF8.GetString(Decompress(body, length));
            return upload;
        }

        // Hard cap decompression at declared length so nobody can zip-bomb the server
        private static byte[] Decompress(byte[] body, int length)
        {
            byte[] output = new byte[length];
            using var zip = new GZipStream(new MemoryStream(body), CompressionMode.Decompress);
            int read = 0;
            while (read < length)
            {
                int count = zip.Read(output, read, length - read);
                if (count == 0)
                    throw new FormatException("report shorter than declared");

                read += count;
            }

            if (zip.Read(new byte[1], 0, 1) != 0)
                throw new FormatException("report longer than declared");

            return output;
        }

        private static string? Store(ZNetPeer peer, Upload upload, out string? error)
        {
            error = null;
            string directory = Directory()!;
            DateTime now = DateTime.UtcNow;
            (string stamp, string suffix) = UniqueName(now);
            string reference = stamp + "-" + suffix;
            string player = NameOf(peer);
            string host = Clean(peer.m_socket.GetHostName());
            string file = SubmissionName(stamp, player, host, suffix);
            // Still save the player's report even if building the server half blows up
            string server;
            try
            {
                string[]? probe = upload.Point.HasValue ? WorldProbe.Capture(upload.Point.Value, upload.Looked) : null;
                server = DiagnosticReport.Snapshot(compact: false, probe);
            }
            catch (Exception failure)
            {
                server = "The server could not build its report: " + failure + "\n";
            }

            string b = Body(reference, upload, peer, player, host, now, server);
            try
            {
                System.IO.Directory.CreateDirectory(directory);
                DiagFiles.Write(Path.Combine(directory, file), b);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                DiagLog.Error("DiagLayer could not save a player report: " + failure);
                error = "the server could not write the report";
                return null;
            }

            // The report is saved from here on, whatever happens to the list
            AddToIndex(directory, IndexRow(now, reference, upload, peer.m_uid, player, host, file));
            Prune(directory);
            return reference;
        }

        private static void AddToIndex(string directory, string row)
        {
            try
            {
                string index = Path.Combine(directory, Index);
                File.AppendAllText(
                    index,
                    (File.Exists(index) ? "" : IndexHeader + "\n") + row,
                    new UTF8Encoding(false)
                );
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                DiagLog.Error("DiagLayer saved a player report but could not add it to " + Index + ": " + failure);
            }
        }

        private static string SubmissionName(string stamp, string player, string host, string suffix)
        {
            string[] parts = new string[NamePartCount];
            parts[(int)NamePart.Stamp] = stamp;
            parts[(int)NamePart.Player] = Safe(player, 24);
            parts[(int)NamePart.PlatformId] = Safe(host, 40);
            parts[(int)NamePart.Suffix] = suffix;
            return string.Join("-", parts) + ".md";
        }

        private static bool IsSubmission(string fileName)
        {
            string[] parts = Path.GetFileNameWithoutExtension(fileName).Split('-');
            return parts.Length == NamePartCount
                && DateTime.TryParseExact(
                    parts[(int)NamePart.Stamp],
                    StampFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out _
                )
                && parts[(int)NamePart.Suffix].Length == SuffixLength
                && parts[(int)NamePart.Suffix].All(Uri.IsHexDigit);
        }

        private static string IndexRow(
            DateTime now,
            string reference,
            Upload upload,
            long peer,
            string player,
            string host,
            string file
        )
        {
            string[] row = new string[Enum.GetNames(typeof(IndexColumn)).Length];
            row[(int)IndexColumn.ReceivedUtc] = now.ToString("O", CultureInfo.InvariantCulture);
            row[(int)IndexColumn.Reference] = reference;
            row[(int)IndexColumn.Kind] = upload.Kind;
            row[(int)IndexColumn.Player] = player;
            row[(int)IndexColumn.PlatformId] = host;
            row[(int)IndexColumn.Peer] = peer.ToString(CultureInfo.InvariantCulture);
            row[(int)IndexColumn.File] = file;
            row[(int)IndexColumn.Note] = upload.Note;
            return string.Join("\t", row) + "\n";
        }

        internal static string? Directory() =>
            ChestDiagnostics.Directory == null ? null : Path.Combine(ChestDiagnostics.Directory, "submissions");

        internal static void Prune(string? directory)
        {
            if (directory == null || !System.IO.Directory.Exists(directory))
                return;

            try
            {
                var info = new DirectoryInfo(directory);
                foreach (FileInfo temporary in info.GetFiles("*.md.tmp"))
                {
                    if (IsSubmission(Path.GetFileNameWithoutExtension(temporary.Name)))
                        DiagFiles.Delete(temporary);
                }

                FileInfo[] files = info.GetFiles("*.md")
                    .Where(file => IsSubmission(file.Name))
                    .OrderByDescending(file => file.Name, StringComparer.Ordinal)
                    .ToArray();

                var perReporter = new Dictionary<string, int>(StringComparer.Ordinal);

                string oldest = DateTime
                    .UtcNow.AddDays(-RetainedDays)
                    .ToString(StampFormat, CultureInfo.InvariantCulture);

                int kept = 0;
                long total = 0;
                var gone = new HashSet<string>(StringComparer.Ordinal);
                foreach (FileInfo file in files)
                {
                    string[] parts = file.Name.Split('-');
                    string reporter = parts[(int)NamePart.PlatformId];
                    int count = perReporter.TryGetValue(reporter, out int seen) ? seen : 0;
                    if (
                        string.CompareOrdinal(parts[(int)NamePart.Stamp], oldest) < 0
                        || count >= PerReporter
                        || kept >= RetainedFiles
                        || total + file.Length > RetainedBytes
                    )
                    {
                        if (DiagFiles.Delete(file))
                            gone.Add(file.Name);
                        continue;
                    }

                    perReporter[reporter] = count + 1;
                    total += file.Length;
                    kept++;
                }

                string index = Path.Combine(directory, Index);
                if (gone.Count == 0 || !File.Exists(index))
                    return;

                IEnumerable<string> lines = File.ReadAllLines(index)
                    .Where(line =>
                    {
                        string[] fields = line.Split('\t');
                        return fields.Length <= (int)IndexColumn.File || !gone.Contains(fields[(int)IndexColumn.File]);
                    });

                DiagFiles.Write(index, string.Join("\n", lines) + "\n");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                DiagLog.Error("DiagLayer could not prune player reports: " + error);
            }
        }

        private static void Ack(ZRpc rpc, long id, bool saved, string message)
        {
            var package = new ZPackage();
            package.Write(Format);
            package.Write(id);
            package.Write(saved);
            WriteText(package, message);
            rpc.Invoke(AckRpc, package);
        }

        private static void Refuse(ZRpc rpc, ZNetPeer peer, long id, string reason)
        {
            int count = (rejections.TryGetValue(peer.m_uid, out int seen) ? seen : 0) + 1;
            rejections[peer.m_uid] = count;

            if (count <= LoggedRejections)
            {
                ChestDiagnostics.RecordText(
                    "report-upload-rejected",
                    "peer="
                        + peer.m_uid
                        + ";player="
                        + NameOf(peer)
                        + ";reason="
                        + reason
                        + (count == LoggedRejections ? ";further rejections for this peer are not logged" : "")
                );
            }

            Ack(rpc, id, false, reason);
        }

        // Valheim's ZPackage.ReadString blindly allocates whatever byte count the sender claims!!!
        // Send length-prefixed byte[] instead unless you want someone OOMing the server :D
        internal static void WriteText(ZPackage package, string text) => package.Write(Encoding.UTF8.GetBytes(text));

        internal static string ReadText(ZPackage package, int limit) =>
            Encoding.UTF8.GetString(ReadBytes(package, limit));

        private static byte[] ReadBytes(ZPackage package, int limit)
        {
            int length = package.ReadInt();
            if (length < 0 || length > limit || length > package.Size() - package.GetPos())
                throw new FormatException("field length out of range");

            return package.ReadByteArray(length);
        }

        internal static void WritePoint(ZPackage package, Vector3? point, ZDOID looked)
        {
            package.Write(point.HasValue);
            if (!point.HasValue)
                return;

            package.Write(point.Value);
            package.Write(looked);
        }

        internal static Vector3? ReadPoint(ZPackage package, out ZDOID looked)
        {
            looked = ZDOID.None;
            if (!package.ReadBool())
                return null;

            Vector3 point = package.ReadVector3();
            looked = package.ReadZDOID();
            float sum = point.x + point.y + point.z;
            if (float.IsNaN(sum) || float.IsInfinity(sum))
                throw new FormatException("invalid position");

            return point;
        }

        // Sortable down to the millisecond, plus a few random characters for two files in the same one
        internal static (string Stamp, string Suffix) UniqueName(DateTime now) =>
            (
                now.ToString(StampFormat, CultureInfo.InvariantCulture),
                Guid.NewGuid().ToString("N").Substring(0, SuffixLength)
            );

        internal static string Clean(string value) => new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();

        private static string Body(
            string reference,
            Upload upload,
            ZNetPeer peer,
            string player,
            string host,
            DateTime now,
            string server
        )
        {
            var b = new StringBuilder();
            b.Append("# DiagLayer player report ").AppendLine(reference).AppendLine();
            b.AppendLine(
                "- Reporter: "
                    + (player.Length == 0 ? "unknown" : player)
                    + " (platform ID "
                    + (host.Length == 0 ? "unknown" : host)
                    + ", peer "
                    + peer.m_uid
                    + ")"
            );
            b.AppendLine(
                "- Client claims: "
                    + (upload.Name.Length == 0 ? "no name" : upload.Name)
                    + " (player ID "
                    + upload.PlayerId
                    + ")"
                    + (
                        upload.Name.Length > 0 && upload.Name != player
                            ? ". This differs from the name the connection logged in with."
                            : ""
                    )
            );
            b.AppendLine(
                "- Kind: "
                    + upload.Kind
                    + (upload.Kind == KindLast ? " (the client's report from its previous session)" : "")
            );

            if (upload.Note.Length > 0)
                b.AppendLine("- Note: " + upload.Note);

            b.AppendLine(
                "- Received "
                    + now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + " UTC. Client clock "
                    + upload.ClientUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + " UTC, offset "
                    + (upload.ClientUtc - now).TotalSeconds.ToString("+0;-0", CultureInfo.InvariantCulture)
                    + " s."
            );
            b.AppendLine(
                    "- Upload: "
                        + upload.Compressed
                        + " bytes compressed, "
                        + Encoding.UTF8.GetByteCount(upload.Text)
                        + " bytes of text."
                )
                .AppendLine();
            b.AppendLine("---").AppendLine().Append(upload.Text.TrimEnd()).AppendLine().AppendLine();
            b.AppendLine("---").AppendLine().AppendLine("# Server report at receipt").AppendLine().Append(server);
            return b.ToString();
        }

        private static string Safe(string value, int length)
        {
            string safe = new string(value.Where(c => c < 128 && (char.IsLetterOrDigit(c) || c == '_')).ToArray());
            return safe.Length == 0 ? "unknown" : Clip(safe, length);
        }

        private static string Clip(string value, int length) =>
            value.Length <= length ? value : value.Substring(0, length);

        internal static void Clear()
        {
            buckets.Clear();
            rejections.Clear();
            pending = null;
            ServerAccepts = false;
        }
    }
}
