using System.IO;
using BepInEx;

namespace DiagLayer
{
    [BepInPlugin(Guid, "DiagLayer", "0.1.0")]
    [BepInDependency(KnownMods.CrossModCompat, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(KnownMods.DeepNorthCompat, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "DiagLayer";
        internal const string DefaultDiagnosticsFolder = "DiagLayer";
        internal static Plugin? Instance;

        private void Awake()
        {
            Instance = this;
            DiagLog.Info = message => Logger.LogInfo(message);
            DiagLog.Warning = message => Logger.LogWarning(message);
            DiagLog.Error = message => Logger.LogError(message);

            bool diagnostics = Config
                .Bind(
                    "Diagnostics",
                    "Enabled",
                    true,
                    "Record chest, crafting, network and error events, and enable the /dl_report and /dl_mark "
                        + "chat commands. Every setting in this section needs it on. Restart after changing."
                )
                .Value;

            string directory = Config
                .Bind(
                    "Diagnostics",
                    "Directory",
                    "",
                    "Empty uses BepInEx/"
                        + DefaultDiagnosticsFolder
                        + ". Otherwise use an absolute directory path. Restart after changing."
                )
                .Value;

            DiagnosticReport.ServerAccess = Config
                .Bind(
                    "Diagnostics",
                    "Server report access",
                    DiagnosticReport.Access.Admins,
                    "Servers only. Who may fetch the server's report with /dl_report: "
                        + "Nobody, Admins (adminlist.txt) or Everyone."
                )
                .Value;

            ReportUpload.Send = Config
                .Bind(
                    "Diagnostics",
                    "Send reports to server",
                    true,
                    "Clients only. /dl_mark and /dl_report also send your report to the server you play on, which "
                        + "saves it for the server's operator. Folder paths and network addresses are removed first. "
                        + "Turn off to keep reports on this computer. Restart after changing."
                )
                .Value;

            ReportUpload.Accept = Config
                .Bind(
                    "Diagnostics",
                    "Accept player reports",
                    true,
                    "Servers only. Save the reports players send with /dl_mark and /dl_report in the diagnostics "
                        + "folder's submissions folder. Turn off to refuse them. Restart after changing."
                )
                .Value;

            if (!diagnostics)
                return;

            ChestDiagnostics.Configure(
                string.IsNullOrWhiteSpace(directory)
                    ? Path.Combine(Paths.BepInExRootPath, DefaultDiagnosticsFolder)
                    : directory,
                DiagLog.IsServer(),
                8 * 1024 * 1024
            );

            if (!ChestDiagnostics.Enabled)
                return;

            DiagnosticReport.Listen();
            DiagnosticReport.PreservePrevious();
            DiagnosticsPatch.Install();
            CompatBridge.Attach();
            DiagnosticReport.RegisterCommands();
        }

        private void Start()
        {
            if (!ChestDiagnostics.Enabled)
                return;

            DiagnosticsPatch.Verify();
            CompatBridge.Attach();
            DiagnosticReport.Prewarm();
        }

        private void Update() => DiagnosticReport.Tick();

        private void OnDestroy()
        {
            CompatBridge.Detach();
            DiagnosticsPatch.Reset();
            ContainerTracker.Reset();
            DiagnosticReport.StopListening();
            ChestDiagnostics.Disable();

            if (ReferenceEquals(Instance, this))
                Instance = null;
        }
    }
}
