using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DiagLayer
{
    // File writes and cleanup shared by the event log, reports and player submissions
    internal static class DiagFiles
    {
        private static readonly HashSet<string> stuck = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Cleanup is housekeeping. One locked file must not stop the rest of it or fail whatever was just written.
        internal static bool Delete(FileInfo file)
        {
            try
            {
                file.Delete();
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (stuck.Add(file.FullName))
                    DiagLog.Warning(
                        "DiagLayer could not delete an old file and will try again later: " + error.Message
                    );

                return false;
            }
        }

        // Write a copy next to the target and swap it in, so a crash mid-write leaves the old file alone
        internal static void Write(string path, string text)
        {
            string temporary = path + ".tmp";
            try
            {
                File.WriteAllText(temporary, text, new UTF8Encoding(false));
                Replace(temporary, path);
            }
            catch
            {
                Delete(new FileInfo(temporary));
                throw;
            }
        }

        internal static void Replace(string source, string target)
        {
            if (File.Exists(target))
                File.Replace(source, target, null);
            else
                File.Move(source, target);
        }
    }
}
