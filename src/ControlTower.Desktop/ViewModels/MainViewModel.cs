using System;
using System.Collections.Generic;
using System.IO;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.UseCases;
using ControlTower.Infrastructure.Diagnostics;
using ControlTower.Infrastructure.Launch;
using ControlTower.Infrastructure.Theme;
namespace ControlTower.Desktop.ViewModels
{
    public sealed class MainViewModel : ObservableObject
    {
        private readonly ControlTowerService _service;
        private readonly IShellLauncher _shellLauncher;
        private readonly IUpdateService _updateService;
        private readonly UpdateOptions _updateOptions;
        private readonly IList<ProjectOverview> _allProjects;
        private ProjectOverview _selectedProject;
        private string _statusMessage;
        private bool _isBusy;
        private string _selectedSortMode;
        private string _searchText;
        private bool _showAttentionOnly;
        private bool _isUpdateAvailable;
        private string _updateChipTooltip;
        private UpdateCheckResult _lastUpdateCheckResult;
        private int _updateCommitsBehind;

        // Tracks the most recent selection a refresh was kicked off for. When a
        // background refresh completes we only apply its result if the user is
        // still looking at that same project (otherwise a slow SSH refresh from
        // a previous click could clobber a newer selection).
        private int _refreshGeneration;

        // Latches true the first time the user invokes "Open Code RunAs Admin"
        // in this app session. Windows / VS Code will refuse a subsequent
        // non-elevated launch when an elevated VS Code instance is already
        // running ("It is not possible to run this software with elevated
        // privileges mixed..."), so once the user has chosen the admin path
        // we disable the regular Open Code button for the rest of the session
        // and force them to keep using Open Code RunAs Admin. This is a known
        // VS Code limitation, not something we can work around per-project.
        private bool _codeAdminLatched;

        // Archive sync (reserved "Archive" project group safety-net). Both
        // are set by MainWindow after session construction. The storage root
        // is always the one global effective root.
        public IArchiveSyncService ArchiveSyncService { get; set; }
        public IArchiveSyncSafetyService ArchiveSyncSafetyService { get; set; }
        public IArchiveStateStore ArchiveStateStore { get; set; }
        public string ArchiveStorageRootPath { get; set; }
        /// <summary>
        /// Production wiring supplies a canonical, complete inventory factory.
        /// Tests may explicitly supply <see cref="ArchiveWorkingSourceInventory"/>
        /// when exercising the service-facing safety contract in isolation.
        /// </summary>
        public Func<ArchiveWorkingSourceInventory> ArchiveWorkingSourceInventoryProvider { get; set; }
        public ArchiveWorkingSourceInventory ArchiveWorkingSourceInventory { get; set; }
        private bool _archiveSyncActive;
        private string _archiveSyncStatusText;
        private double _archiveSyncProgressPercent;
        private ArchiveSyncOutcome _lastArchiveSyncOutcome;
        private string _archiveSyncBlockedMessage;

        public MainViewModel(ControlTowerService service)
            : this(service, null, null, null)
        {
        }

        public MainViewModel(ControlTowerService service, IShellLauncher shellLauncher)
            : this(service, shellLauncher, null, null)
        {
        }

        public MainViewModel(
            ControlTowerService service,
            IShellLauncher shellLauncher,
            IUpdateService updateService,
            UpdateOptions updateOptions)
        {
            _service = service;
            _shellLauncher = shellLauncher ?? new WindowsShellLauncher();
            _updateService = updateService;
            _updateOptions = updateOptions ?? UpdateOptions.Defaults();
            _allProjects = new List<ProjectOverview>();
            Projects = new ObservableCollection<ProjectRow>();
            _selectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Tally = new ObservableCollection<PortfolioTallyItem>();
            SortModes = new ObservableCollection<string>
            {
                ProjectSortModes.Name,
                ProjectSortModes.NeedsAttention,
                ProjectSortModes.RecentActivity
            };
            _selectedSortMode = ProjectSortModes.Default;
            _statusMessage = "Loading...";
            AppVersion = ResolveAppVersion();

            RefreshCommand = new DelegateCommand(RefreshSelected);
            RefreshAllCommand = new DelegateCommand(() => { _ = SeedLocalStatesAsync(); });
            OpenCodeForCommand = new DelegateCommand<ProjectOverview>(p => Launch(p, LaunchTargetKind.Code), p => RowHasLocal(p) || RowHasSsh(p));
            OpenRemoteForCommand = new DelegateCommand<ProjectOverview>(p => Launch(p, LaunchTargetKind.RemoteCode), RowHasSsh);
            OpenGitHubForCommand = new DelegateCommand<ProjectOverview>(p => Launch(p, LaunchTargetKind.GitHub), p => p != null && !string.IsNullOrWhiteSpace(p.GitHubUrl));
            OpenAdoForCommand = new DelegateCommand<ProjectOverview>(p => Launch(p, LaunchTargetKind.Ado), p => p != null && !string.IsNullOrWhiteSpace(p.AdoUrl));
            FilterByStateCommand = new DelegateCommand<PortfolioTallyItem>(FilterByState);
            RefreshSelectedManyCommand = new DelegateCommand(() => { _ = RefreshSelectedManyAsync(); }, () => HasSelection);
            OpenAllSelectedCommand = new DelegateCommand(OpenAllSelected, () => HasSelection);
            ClearSelectionCommand = new DelegateCommand(ClearSelection, () => HasSelection);
            OpenCodeCommand = new DelegateCommand(OpenCode);
            OpenCodeAdminCommand = new DelegateCommand(OpenCodeAdmin);
            OpenRemoteCommand = new DelegateCommand(OpenRemote);
            OpenGitHubCommand = new DelegateCommand(OpenGitHub);
            OpenAdoCommand = new DelegateCommand(OpenAdo);
            OpenPlanCommand = new DelegateCommand(OpenPlan);
            ViewLogCommand = new DelegateCommand(ViewLog);
        }

        public string AppVersion { get; }

        private static string ResolveAppVersion()
        {
            var asm = Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                // Strip any trailing build metadata noise from SourceLink
                var plus = info.IndexOf('+');
                if (plus >= 0 && info.Length - plus > 12)
                {
                    info = info.Substring(0, plus + 8);
                }
                return "v" + info;
            }
            return "v" + (asm.GetName().Version?.ToString(3) ?? "0.0.0");
        }

        public ObservableCollection<ProjectRow> Projects { get; private set; }

        private readonly HashSet<string> _selectedIds;

        private ProjectRow _selectedRow;

        /// <summary>
        /// The focused row (drives the detail rail). Single-selection; the bulk
        /// action set is tracked separately via the per-row checkboxes.
        /// </summary>
        public ProjectRow SelectedRow
        {
            get { return _selectedRow; }
            set
            {
                if (ReferenceEquals(_selectedRow, value))
                {
                    return;
                }

                _selectedRow = value;
                OnPropertyChanged();
                SelectedProject = value == null ? null : value.Project;
            }
        }

        /// <summary>Number of projects checked for a bulk action (across all states).</summary>
        public int SelectedCount
        {
            get { return _selectedIds.Count; }
        }

        public bool HasSelection
        {
            get { return _selectedIds.Count > 0; }
        }

        /// <summary>Snapshot of the checked project ids, for bulk push/library flows.</summary>
        public IReadOnlyCollection<string> SelectedProjectIds
        {
            get { return _selectedIds.ToList(); }
        }

        /// <summary>
        /// Footer status line, e.g. "Loaded 41 projects · 2 need attention ·
        /// last scan 16:24". Recomputed whenever the portfolio or scan state
        /// changes.
        /// </summary>
        public string PortfolioSummaryLine
        {
            get
            {
                var total = _allProjects.Count;
                var attention = _allProjects.Count(p => p.RepoState == RepoState.Attention);
                var line = "Loaded " + total + " project" + (total == 1 ? string.Empty : "s") +
                           "  ·  " + attention + " need attention";
                if (!string.IsNullOrEmpty(_lastScanText))
                {
                    line += "  ·  " + _lastScanText;
                }
                return line;
            }
        }

        /// <summary>
        /// Human summary for the bulk bar, e.g. "3 selected" or
        /// "5 selected · 2 hidden by filter" when some checked rows are filtered out.
        /// </summary>
        public string SelectionSummary
        {
            get
            {
                var total = _selectedIds.Count;
                if (total == 0)
                {
                    return string.Empty;
                }

                var visible = Projects.Count(r => r.IsSelected);
                var hidden = total - visible;
                var text = total + " selected";
                if (hidden > 0)
                {
                    text += "  ·  " + hidden + " hidden by filter";
                }
                return text;
            }
        }

        /// <summary>Header "select all" — reflects/sets the checked state of every visible row.</summary>
        public bool AllVisibleSelected
        {
            get { return Projects.Count > 0 && Projects.All(r => r.IsSelected); }
            set
            {
                foreach (var row in Projects)
                {
                    row.IsSelected = value;
                }
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// At-a-glance portfolio summary: count of projects per repo state,
        /// computed across the whole portfolio (not the filtered view).
        /// </summary>
        public ObservableCollection<PortfolioTallyItem> Tally { get; private set; }

        public ObservableCollection<string> SortModes { get; private set; }

        public ProjectOverview SelectedProject
        {
            get { return _selectedProject; }
            set
            {
                if (ReferenceEquals(_selectedProject, value))
                {
                    return;
                }

                _selectedProject = value;
                OnPropertyChanged();
                OnPropertyChanged("CanOpenCode");
                OnPropertyChanged("CanOpenCodeNormal");
                OnPropertyChanged("CanOpenCodeAdmin");
                OnPropertyChanged("OpenCodeDisabledTooltip");
                OnPropertyChanged("SelectedLaunch");
                OnPropertyChanged("OpenCodeLabel");
                OnPropertyChanged("CanOpenRemote");
                OnPropertyChanged("CanOpenGitHub");
                OnPropertyChanged("CanOpenAdo");
                OnPropertyChanged("CanOpenPlan");
                OnPropertyChanged("CanManageProject");
                _copilotAgentModeIndex = _selectedProject != null && _selectedProject.CopilotAutostart != null &&
                                         !string.IsNullOrWhiteSpace(_selectedProject.CopilotAutostart.AgentName)
                    ? 1
                    : 0;
                RaiseCopilotPropertyChanged();
                foreach (var name in VsCodeMaintenanceProperties)
                {
                    OnPropertyChanged(name);
                }
                if (_selectedProject != null)
                {
                    // M-01: selection no longer auto-triggers a refresh.
                    // We show the cached overview immediately; the user
                    // hits the explicit Refresh button when they want a
                    // fresh git/SSH scan. Avoids per-click SSH round-trips
                    // and keeps the orientation loop fast (spec §1/§8).
                    StatusMessage = _selectedProject.StatusLine;
                }
            }
        }

        public string SelectedSortMode
        {
            get { return _selectedSortMode; }
            set
            {
                if (_selectedSortMode == value)
                {
                    return;
                }

                _selectedSortMode = value;
                OnPropertyChanged();
                ApplyProjectView();
            }
        }

        public bool ShowAttentionOnly
        {
            get { return _showAttentionOnly; }
            set
            {
                if (_showAttentionOnly == value)
                {
                    return;
                }

                _showAttentionOnly = value;
                OnPropertyChanged();
                ApplyProjectView();
            }
        }

        public string SearchText
        {
            get { return _searchText; }
            set
            {
                if (_searchText == value)
                {
                    return;
                }

                _searchText = value;
                OnPropertyChanged();
                ApplyProjectView();
            }
        }

        public string StatusMessage
        {
            get { return _statusMessage; }
            set
            {
                _statusMessage = value;
                OnPropertyChanged();
            }
        }

        public bool IsBusy
        {
            get { return _isBusy; }
            set
            {
                if (_isBusy == value)
                {
                    return;
                }

                _isBusy = value;
                OnPropertyChanged();
            }
        }

        /// <summary>True while an archive sync pass is running; drives the bottom status bar progress bar.</summary>
        public bool ArchiveSyncActive
        {
            get { return _archiveSyncActive; }
            set
            {
                if (_archiveSyncActive == value)
                {
                    return;
                }

                _archiveSyncActive = value;
                OnPropertyChanged();
            }
        }

        public string ArchiveSyncStatusText
        {
            get { return _archiveSyncStatusText; }
            set
            {
                _archiveSyncStatusText = value;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// Typed result of the most recent <see cref="RunArchiveSyncAsync"/>
        /// call — including why it was refused, when it was — so callers
        /// (the view, or a test) can react to the real outcome instead of
        /// parsing <see cref="ArchiveSyncStatusText"/>.
        /// </summary>
        public ArchiveSyncOutcome LastArchiveSyncOutcome
        {
            get { return _lastArchiveSyncOutcome; }
            private set
            {
                _lastArchiveSyncOutcome = value;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// Raised once per <see cref="RunArchiveSyncAsync"/> call, after
        /// <see cref="LastArchiveSyncOutcome"/> is updated. Only ever raised
        /// from an explicit user-requested sync — never from the background
        /// portfolio scan — so a subscriber (e.g. a blocking dialog) never
        /// spams the user on its own.
        /// </summary>
        public event EventHandler<ArchiveSyncOutcome> ArchiveSyncCompleted;

        /// <summary>
        /// The full safety-refusal message for the most recent
        /// <see cref="RunArchiveSyncAsync"/> call, or <c>null</c> when that
        /// call was not refused. Distinct from <see cref="ArchiveSyncStatusText"/>
        /// (which also carries in-progress/background-refresh text) so a
        /// modal or other "this must be unmistakable" surface can react to
        /// the refusal alone, without parsing the footer string.
        /// </summary>
        public string ArchiveSyncBlockedMessage
        {
            get { return _archiveSyncBlockedMessage; }
            private set
            {
                _archiveSyncBlockedMessage = value;
                OnPropertyChanged();
            }
        }

        /// <summary>0-100 completion percentage across all archived projects in the current pass.</summary>
        public double ArchiveSyncProgressPercent
        {
            get { return _archiveSyncProgressPercent; }
            set
            {
                _archiveSyncProgressPercent = value;
                OnPropertyChanged();
            }
        }

        public bool IsUpdateAvailable
        {
            get { return _isUpdateAvailable; }
            private set
            {
                if (_isUpdateAvailable == value)
                {
                    return;
                }

                _isUpdateAvailable = value;
                OnPropertyChanged();
            }
        }

        public int UpdateCommitsBehind
        {
            get { return _updateCommitsBehind; }
            private set
            {
                if (_updateCommitsBehind == value)
                {
                    return;
                }

                _updateCommitsBehind = value;
                OnPropertyChanged();
            }
        }

        public string UpdateChipTooltip
        {
            get { return _updateChipTooltip; }
            private set
            {
                if (_updateChipTooltip == value)
                {
                    return;
                }

                _updateChipTooltip = value;
                OnPropertyChanged();
            }
        }

        public UpdateCheckResult LastUpdateCheckResult
        {
            get { return _lastUpdateCheckResult; }
            private set
            {
                _lastUpdateCheckResult = value;
                OnPropertyChanged();
            }
        }

        public UpdateOptions UpdateOptions
        {
            get { return _updateOptions; }
        }

        /// <summary>
        /// Project id the shell would like restored after the next portfolio
        /// load completes. Used when the service graph rebuilds (e.g. after
        /// Settings save) so the user's prior selection survives.
        /// </summary>
        public string PendingSelectionId { get; set; }

        public bool CanOpenCode
        {
            get
            {
                // Local "Open Code" needs a real local clone. SSH/remote-only
                // projects (LocalPath "Not available") use Open Remote instead,
                // so they must not enable the local code button.
                return SelectedProject != null &&
                       !string.IsNullOrWhiteSpace(SelectedProject.LocalPath) &&
                       !string.Equals(SelectedProject.LocalPath, "Not available", StringComparison.OrdinalIgnoreCase);
            }
        }

        // Drives the non-elevated "Open Code" button. Once the user has used
        // "Open Code RunAs Admin" in this session we keep this disabled, because
        // VS Code refuses to launch a non-elevated instance while an elevated
        // one is already running on the same desktop.
        public bool CanOpenCodeNormal
        {
            get
            {
                // Only VS Code has the mixed-elevation limitation; other
                // environments (terminal CLIs, custom editors) also handle SSH.
                if (SelectedLaunch != null && SelectedLaunch.Id != LaunchEnvironmentCatalog.VsCodeId)
                {
                    return CanOpenCode || CanOpenRemote;
                }

                return CanOpenCode && !_codeAdminLatched;
            }
        }

        // Tooltip text for the regular Open Code button. Stays informational
        // until the admin button has been used, then explains why the button
        // is greyed out so the user knows to keep using RunAs Admin.
        public string OpenCodeDisabledTooltip
        {
            get
            {
                var launch = SelectedLaunch;
                if (_codeAdminLatched && (launch == null || launch.Id == LaunchEnvironmentCatalog.VsCodeId))
                {
                    return "Disabled for this session: VS Code was launched as Administrator. " +
                           "Use 'Open Code RunAs Admin' for any further projects until you close all elevated VS Code windows and restart Developer Control Tower.";
                }
                return "Open this project in " + (launch == null ? "VS Code" : launch.Name) + ".";
            }
        }

        private LaunchEnvironmentCatalog _launchEnvironments = LaunchEnvironmentCatalog.CreateDefault();
        private readonly Dictionary<string, LaunchEnvironmentDisplay> _launchDisplays = new Dictionary<string, LaunchEnvironmentDisplay>(StringComparer.Ordinal);

        /// <summary>Launch environments from settings. Set by the shell before the portfolio loads.</summary>
        public LaunchEnvironmentCatalog LaunchEnvironments
        {
            get { return _launchEnvironments; }
            set
            {
                _launchEnvironments = value ?? LaunchEnvironmentCatalog.CreateDefault();
                _launchDisplays.Clear();
                OnPropertyChanged();
                OnPropertyChanged("SelectedLaunch");
                OnPropertyChanged("OpenCodeLabel");
                OnPropertyChanged("CanOpenCodeNormal");
                OnPropertyChanged("OpenCodeDisabledTooltip");
                foreach (var name in VsCodeMaintenanceProperties)
                {
                    OnPropertyChanged(name);
                }
            }
        }

        /// <summary>Effective launch environment for a project (its own choice, else the global default).</summary>
        public LaunchEnvironmentDisplay ResolveLaunch(ProjectOverview project)
        {
            if (project == null)
            {
                return null;
            }

            var usesDefault = string.IsNullOrWhiteSpace(project.LaunchEnvironment) ||
                              _launchEnvironments.IsUnknown(project.LaunchEnvironment);
            var environment = _launchEnvironments.Resolve(project.LaunchEnvironment);
            var key = environment.Id + (usesDefault ? "|default" : string.Empty);
            if (!_launchDisplays.TryGetValue(key, out var display))
            {
                display = new LaunchEnvironmentDisplay(environment, LaunchEnvironmentIconCache.Get(environment), usesDefault);
                _launchDisplays[key] = display;
            }

            return display;
        }

        public LaunchEnvironmentDisplay SelectedLaunch
        {
            get { return ResolveLaunch(SelectedProject); }
        }

        /// <summary>Label for the primary open button, e.g. "_Open in Claude Code".</summary>
        public string OpenCodeLabel
        {
            get
            {
                var launch = SelectedLaunch;
                return launch == null ? "Open _Code" : "_Open in " + launch.Name.Replace("_", "__");
            }
        }

        /// <summary>
        /// True when the primary open action should go through the project's
        /// environment even for SSH-only projects (terminal environments run
        /// ssh themselves; the VS Code path keeps its local/remote split).
        /// </summary>
        public bool PrefersEnvironmentLaunch(ProjectOverview project)
        {
            var launch = ResolveLaunch(project);
            return launch != null && launch.Id != LaunchEnvironmentCatalog.VsCodeId;
        }

        /// <summary>One-off launch in a specific environment without changing the project's setting.</summary>
        public void LaunchWith(ProjectOverview project, string environmentId)
        {
            LaunchWithAsync(project, environmentId);
        }

        private async void LaunchWithAsync(ProjectOverview project, string environmentId)
        {
            if (project == null)
            {
                StatusMessage = "No project";
                return;
            }

            var projectRef = new ProjectRef { Id = project.Id, Path = project.SourcePath };
            await LaunchAsync(projectRef, LaunchTargetKind.Code, environmentId);
        }

        /// <summary>
        /// Persists a project's launch environment in its project.yml.
        /// Null/empty resets it to the global default.
        /// </summary>
        public void SetProjectLaunchEnvironment(ProjectOverview project, string environmentId)
        {
            if (project == null) return;

            var def = _service.GetProjectDefinition(new ProjectRef { Id = project.Id, Path = project.SourcePath });
            if (def == null)
            {
                StatusMessage = "Could not load project to update.";
                return;
            }

            var request = BuildRequestFromDefinition(def, project.SourcePath);
            request.LaunchEnvironment = LaunchEnvironmentCatalog.Normalize(environmentId);

            var result = _service.RegisterProject(request);
            StatusMessage = result.Success
                ? project.DisplayName + " opens in " + _launchEnvironments.Resolve(request.LaunchEnvironment).DisplayName +
                  (request.LaunchEnvironment.Length == 0 ? " (default)" : string.Empty)
                : result.Message;
            if (result.Success)
            {
                Load();
                ApplyProjectView(def.Id);
            }
        }

        // ------------------------------------------------- copilot autostart

        private static readonly string[] CopilotProperties =
        {
            "CanConfigureCopilot", "CopilotAutostartEnabled", "CopilotOptionsEnabled",
            "CopilotSessionModeIndex", "CopilotSessionNameVisible", "CopilotSessionName",
            "CopilotAgentModeIndex", "CopilotAgentNameVisible", "CopilotAgentName",
            "CopilotYolo", "CopilotCommandPreview", "CopilotHasError", "CopilotHint",
            "CopilotCheckUpdates", "CopilotUpdateCheckVisible",
            "CopilotUpdateChannelIndex", "CopilotUpdateChannelVisible",
            "CopilotIntegratedTerminal", "CopilotIntegratedTerminalVisible",
            "CopilotSectionVisible"
        };

        private static readonly string[] VsCodeMaintenanceProperties =
        {
            "VsCodeMaintenanceVisible", "UpdateVsCodeBeforeOpening", "UpdateVsCodeExtensionsBeforeOpening"
        };

        private int _copilotAgentModeIndex;

        private CopilotAutostart Autostart
        {
            get { return SelectedProject == null ? null : SelectedProject.CopilotAutostart; }
        }

        private VsCodeMaintenance VsCodeMaintenance
        {
            get { return SelectedProject == null ? null : SelectedProject.VsCodeMaintenance; }
        }

        /// <summary>Maintenance is only meaningful for an actual local VS Code launch.</summary>
        public bool VsCodeMaintenanceVisible
        {
            get
            {
                var launch = SelectedLaunch;
                return SelectedProject != null &&
                       CanOpenCode &&
                       launch != null &&
                       string.Equals(launch.Id, LaunchEnvironmentCatalog.VsCodeId, StringComparison.Ordinal) &&
                       string.Equals(
                           Path.GetFileNameWithoutExtension((launch.Environment.Command ?? string.Empty).Trim().Trim('"')),
                           "code",
                           StringComparison.OrdinalIgnoreCase);
            }
        }

        public bool UpdateVsCodeBeforeOpening
        {
            get { return VsCodeMaintenance != null && VsCodeMaintenance.UpdateVsCode; }
            set
            {
                if (VsCodeMaintenance == null || VsCodeMaintenance.UpdateVsCode == value) return;
                VsCodeMaintenance.UpdateVsCode = value;
                PersistVsCodeMaintenance("VS Code update before opening " + (value ? "enabled" : "disabled") + " for " + SelectedProject.DisplayName);
            }
        }

        public bool UpdateVsCodeExtensionsBeforeOpening
        {
            get { return VsCodeMaintenance != null && VsCodeMaintenance.UpdateExtensions; }
            set
            {
                if (VsCodeMaintenance == null || VsCodeMaintenance.UpdateExtensions == value) return;
                VsCodeMaintenance.UpdateExtensions = value;
                PersistVsCodeMaintenance("VS Code extension update before opening " + (value ? "enabled" : "disabled") + " for " + SelectedProject.DisplayName);
            }
        }

        /// <summary>
        /// Hides the whole Copilot block for environments that cannot run it.
        /// Claude Code and other agent CLIs take different options, so offering
        /// Copilot settings there would promise something launch never does.
        /// </summary>
        public bool CopilotSectionVisible
        {
            get
            {
                var launch = SelectedLaunch;
                return launch == null || launch.SupportsCopilotAutostart;
            }
        }

        public bool CanConfigureCopilot
        {
            get
            {
                return SelectedProject != null &&
                       SelectedProject.CopilotAutostart != null &&
                       CopilotSectionVisible;
            }
        }

        /// <summary>Master switch; every other option stays disabled until this is on.</summary>
        public bool CopilotAutostartEnabled
        {
            get { return Autostart != null && Autostart.Enabled; }
            set
            {
                var autostart = Autostart;
                if (autostart == null || autostart.Enabled == value)
                {
                    return;
                }

                autostart.Enabled = value;
                PersistCopilotAutostart("Copilot CLI autostart " + (value ? "enabled" : "disabled") + " for " + SelectedProject.DisplayName);
            }
        }

        public bool CopilotOptionsEnabled
        {
            get { return CanConfigureCopilot && CopilotAutostartEnabled; }
        }

        /// <summary>0 = resume via the picker, 1 = start a named session, 2 = continue the most recent.</summary>
        public int CopilotSessionModeIndex
        {
            get
            {
                if (Autostart == null)
                {
                    return 0;
                }

                if (Autostart.SessionMode == CopilotSessionMode.Name)
                {
                    return 1;
                }

                return Autostart.SessionMode == CopilotSessionMode.Continue ? 2 : 0;
            }
            set
            {
                var autostart = Autostart;
                var mode = value == 1
                    ? CopilotSessionMode.Name
                    : value == 2 ? CopilotSessionMode.Continue : CopilotSessionMode.Resume;
                if (autostart == null || autostart.SessionMode == mode)
                {
                    return;
                }

                autostart.SessionMode = mode;
                PersistCopilotAutostart("Copilot session: " + DescribeSessionMode(mode));
            }
        }

        private static string DescribeSessionMode(CopilotSessionMode mode)
        {
            if (mode == CopilotSessionMode.Name)
            {
                return "new named session";
            }

            return mode == CopilotSessionMode.Continue ? "continue most recent" : "resume";
        }

        public bool CopilotSessionNameVisible
        {
            get { return CopilotSessionModeIndex == 1; }
        }

        public string CopilotSessionName
        {
            get { return Autostart == null ? string.Empty : Autostart.SessionName; }
            set { SetCopilotName(value, isAgent: false); }
        }

        /// <summary>0 = no agent, 1 = pass --agent.</summary>
        public int CopilotAgentModeIndex
        {
            get
            {
                return Autostart != null && !string.IsNullOrWhiteSpace(Autostart.AgentName)
                    ? 1
                    : _copilotAgentModeIndex;
            }
            set
            {
                var autostart = Autostart;
                var index = value == 1 ? 1 : 0;
                if (autostart == null || CopilotAgentModeIndex == index)
                {
                    return;
                }

                _copilotAgentModeIndex = index;
                if (index == 0)
                {
                    autostart.AgentName = string.Empty;
                    PersistCopilotAutostart("Copilot agent: none");
                    return;
                }

                RaiseCopilotPropertyChanged();
            }
        }

        public bool CopilotAgentNameVisible
        {
            get { return CopilotAgentModeIndex == 1; }
        }

        public string CopilotAgentName
        {
            get { return Autostart == null ? string.Empty : Autostart.AgentName; }
            set { SetCopilotName(value, isAgent: true); }
        }

        public bool CopilotYolo
        {
            get { return Autostart != null && Autostart.Yolo; }
            set
            {
                var autostart = Autostart;
                if (autostart == null || autostart.Yolo == value)
                {
                    return;
                }

                autostart.Yolo = value;
                PersistCopilotAutostart("Copilot --yolo " + (value ? "on" : "off"));
            }
        }

        /// <summary>Runs <c>copilot update</c> ahead of the session.</summary>
        public bool CopilotCheckUpdates
        {
            get { return Autostart != null && Autostart.CheckForUpdates; }
            set
            {
                var autostart = Autostart;
                if (autostart == null || autostart.CheckForUpdates == value)
                {
                    return;
                }

                autostart.CheckForUpdates = value;
                PersistCopilotAutostart("Copilot update check " + (value ? "on" : "off"));
            }
        }

        /// <summary>
        /// Hidden for a Copilot-compatible wrapper: it only promises to accept
        /// session options, so the <c>update</c> subcommand is never sent to it.
        /// </summary>
        public bool CopilotUpdateCheckVisible
        {
            get
            {
                var launch = SelectedLaunch;
                return launch == null || launch.Environment.SupportsCopilotUpdateCheck;
            }
        }

        /// <summary>The channel dropdown only matters once the update check is on.</summary>
        public bool CopilotUpdateChannelVisible
        {
            get { return CopilotOptionsEnabled && CopilotCheckUpdates && CopilotUpdateCheckVisible; }
        }

        /// <summary>0 = stable, 1 = prerelease.</summary>
        public int CopilotUpdateChannelIndex
        {
            get { return Autostart != null && Autostart.UpdateChannel == CopilotUpdateChannel.Prerelease ? 1 : 0; }
            set
            {
                var autostart = Autostart;
                var channel = value == 1 ? CopilotUpdateChannel.Prerelease : CopilotUpdateChannel.Stable;
                if (autostart == null || autostart.UpdateChannel == channel)
                {
                    return;
                }

                autostart.UpdateChannel = channel;
                PersistCopilotAutostart("Copilot update channel: " + CopilotAutostart.FormatUpdateChannel(channel));
            }
        }

        /// <summary>Only editor environments can host an integrated terminal.</summary>
        public bool CopilotIntegratedTerminalVisible
        {
            get
            {
                var launch = SelectedLaunch;
                return CopilotOptionsEnabled && (launch == null || !launch.IsTerminal);
            }
        }

        public bool CopilotIntegratedTerminal
        {
            get { return Autostart != null && Autostart.UseIntegratedTerminal; }
            set
            {
                var autostart = Autostart;
                if (autostart == null || autostart.UseIntegratedTerminal == value)
                {
                    return;
                }

                autostart.UseIntegratedTerminal = value;
                PersistCopilotAutostart("Copilot runs in " + (value ? "the VS Code terminal" : "a separate terminal"));
            }
        }

        /// <summary>The command that will run, or the reason it cannot run yet.</summary>
        public string CopilotCommandPreview
        {
            get
            {
                var autostart = Autostart;
                if (autostart == null || !autostart.Enabled)
                {
                    return string.Empty;
                }

                string error;
                if (!autostart.TryBuildArguments(out _, out error))
                {
                    return error;
                }

                // A wrapper's own command and arguments are what actually run;
                // every other route starts Copilot CLI itself.
                var launch = SelectedLaunch;
                if (launch == null || !launch.Environment.CopilotCompatible)
                {
                    return autostart.Describe("copilot");
                }

                var environment = launch.Environment;
                var command = Path.GetFileNameWithoutExtension(environment.Command.Trim().Trim('"'));
                var prefix = string.IsNullOrWhiteSpace(environment.Arguments)
                    ? command
                    : command + " " + environment.Arguments.Trim();
                return autostart.Describe(prefix, environment.SupportsCopilotUpdateCheck);
            }
        }

        public bool CopilotHasError
        {
            get
            {
                var autostart = Autostart;
                string error;
                return autostart != null && autostart.Enabled && !autostart.TryBuildArguments(out _, out error);
            }
        }

        /// <summary>Explains where the session appears for the project's current environment.</summary>
        public string CopilotHint
        {
            get
            {
                if (!CopilotOptionsEnabled)
                {
                    return string.Empty;
                }

                var launch = SelectedLaunch;
                if (launch != null && launch.IsTerminal)
                {
                    return "Runs in the launched terminal.";
                }

                return CopilotIntegratedTerminal
                    ? "Runs in VS Code's terminal via a generated .vscode/tasks.json task (kept out of git). " +
                      "VS Code only runs it when the folder opens in a new window, so close that window first if it is already open."
                    : "VS Code cannot be told to drive its integrated terminal from the command line, so Copilot CLI opens in a terminal beside it.";
            }
        }

        /// <summary>
        /// Shared setter for the two free-text names. Invalid text stays in the
        /// box so the user can correct it, but is never written to disk.
        /// </summary>
        private void SetCopilotName(string value, bool isAgent)
        {
            var autostart = Autostart;
            if (autostart == null)
            {
                return;
            }

            var trimmed = (value ?? string.Empty).Trim();
            var current = isAgent ? autostart.AgentName : autostart.SessionName;
            if (string.Equals(current, trimmed, StringComparison.Ordinal))
            {
                return;
            }

            if (isAgent)
            {
                autostart.AgentName = trimmed;
            }
            else
            {
                autostart.SessionName = trimmed;
            }

            if (trimmed.Length > 0 && !CopilotAutostart.IsValidName(trimmed))
            {
                RaiseCopilotPropertyChanged();
                StatusMessage = (isAgent ? "Agent" : "Session") +
                                " name may only contain letters, numbers, dot, underscore and hyphen. Not saved.";
                return;
            }

            PersistCopilotAutostart("Copilot " + (isAgent ? "agent" : "session name") + " saved");
        }

        /// <summary>
        /// Writes the selected project's autostart options to its project.yml.
        /// The portfolio is not reloaded: the in-memory overview already holds
        /// the new values, and a reload would drop the user's focus mid-edit.
        /// </summary>
        private void PersistCopilotAutostart(string message)
        {
            RaiseCopilotPropertyChanged();

            var project = SelectedProject;
            if (project == null || project.CopilotAutostart == null)
            {
                return;
            }

            var def = _service.GetProjectDefinition(new ProjectRef { Id = project.Id, Path = project.SourcePath });
            if (def == null)
            {
                StatusMessage = "Could not load project to update.";
                return;
            }

            var request = BuildRequestFromDefinition(def, project.SourcePath);
            request.CopilotAutostart = project.CopilotAutostart.Clone();

            var result = _service.RegisterProject(request);
            StatusMessage = result.Success ? message : result.Message;
        }

        private void RaiseCopilotPropertyChanged()
        {
            foreach (var name in CopilotProperties)
            {
                OnPropertyChanged(name);
            }
        }

        private void PersistVsCodeMaintenance(string message)
        {
            foreach (var name in VsCodeMaintenanceProperties) OnPropertyChanged(name);
            var project = SelectedProject;
            if (project == null || project.VsCodeMaintenance == null) return;

            var def = _service.GetProjectDefinition(new ProjectRef { Id = project.Id, Path = project.SourcePath });
            if (def == null)
            {
                StatusMessage = "Could not load project to update.";
                return;
            }

            var request = BuildRequestFromDefinition(def, project.SourcePath);
            request.VsCodeMaintenance = project.VsCodeMaintenance.Clone();
            var result = _service.RegisterProject(request);
            StatusMessage = result.Success ? message : result.Message;
        }

        public bool CanOpenRemote
        {
            get
            {
                return SelectedProject != null &&
                       !string.IsNullOrWhiteSpace(SelectedProject.SshTarget) &&
                       SelectedProject.SshTarget != "Not configured";
            }
        }

        public bool CanOpenGitHub
        {
            get
            {
                return SelectedProject != null &&
                       !string.IsNullOrWhiteSpace(SelectedProject.GitHubUrl);
            }
        }

        public bool CanOpenAdo
        {
            get
            {
                return SelectedProject != null &&
                       !string.IsNullOrWhiteSpace(SelectedProject.AdoUrl);
            }
        }

        public bool CanOpenPlan
        {
            get
            {
                return SelectedProject != null &&
                       (!string.IsNullOrWhiteSpace(SelectedProject.PlanningPath) ||
                        !string.IsNullOrWhiteSpace(SelectedProject.PlanningSource));
            }
        }

        public bool CanManageProject
        {
            get { return SelectedProject != null; }
        }

        public DelegateCommand RefreshCommand { get; private set; }

        public DelegateCommand OpenCodeCommand { get; private set; }

        public DelegateCommand RefreshAllCommand { get; private set; }

        public DelegateCommand<ProjectOverview> OpenCodeForCommand { get; private set; }

        public DelegateCommand<ProjectOverview> OpenRemoteForCommand { get; private set; }

        public DelegateCommand<ProjectOverview> OpenGitHubForCommand { get; private set; }

        public DelegateCommand<ProjectOverview> OpenAdoForCommand { get; private set; }

        public DelegateCommand<PortfolioTallyItem> FilterByStateCommand { get; private set; }

        public DelegateCommand RefreshSelectedManyCommand { get; private set; }

        public DelegateCommand OpenAllSelectedCommand { get; private set; }

        public DelegateCommand ClearSelectionCommand { get; private set; }

        public DelegateCommand OpenCodeAdminCommand { get; private set; }

        public DelegateCommand OpenRemoteCommand { get; private set; }

        public DelegateCommand OpenGitHubCommand { get; private set; }

        public DelegateCommand OpenAdoCommand { get; private set; }

        public DelegateCommand OpenPlanCommand { get; private set; }

        public DelegateCommand ViewLogCommand { get; private set; }

        public void Load()
        {
            ClearStaleArchiveSyncBlockSignal();
            _allProjects.Clear();
            var items = _service.LoadPortfolio();
            foreach (var item in items)
            {
                ApplyArchiveStatus(item);
                _allProjects.Add(item);
            }

            var preferred = PendingSelectionId;
            PendingSelectionId = null;
            ApplyProjectView(preferred);

            if (Projects.Count == 0)
            {
                StatusMessage = "No projects found in portfolio";
            }
        }

        /// <summary>
        /// Asynchronous portfolio load. Runs the IO-heavy
        /// <see cref="ControlTowerService.LoadPortfolio"/> off the UI thread
        /// so window startup never blocks. Surfaces validation/load failures
        /// in <see cref="StatusMessage"/>.
        /// </summary>
        public async Task LoadAsync()
        {
            ClearStaleArchiveSyncBlockSignal();
            IsBusy = true;
            StatusMessage = "Loading portfolio...";

            try
            {
                var items = await Task.Run(() =>
                {
                    try
                    {
                        return (Items: (IReadOnlyList<ProjectOverview>)_service.LoadPortfolio(), Error: (string)null);
                    }
                    catch (Exception ex)
                    {
                        return (Items: (IReadOnlyList<ProjectOverview>)Array.Empty<ProjectOverview>(), Error: ex.Message);
                    }
                }).ConfigureAwait(true);

                _allProjects.Clear();
                foreach (var item in items.Items)
                {
                    ApplyArchiveStatus(item);
                    _allProjects.Add(item);
                }

                var preferred = PendingSelectionId;
                PendingSelectionId = null;
                ApplyProjectView(preferred);

                if (items.Error != null)
                {
                    StatusMessage = "Portfolio load failed: " + items.Error;
                }
                else if (Projects.Count == 0)
                {
                    StatusMessage = "No projects found in portfolio";
                }
                else
                {
                    StatusMessage = "Loaded " + Projects.Count + " project" +
                        (Projects.Count == 1 ? string.Empty : "s") + ".";
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// Background self-update probe. Calls the update service, marshals
        /// the result back to the UI thread, and only flips
        /// <see cref="IsUpdateAvailable"/> when there's a real, clean
        /// fast-forward available. All exceptions are swallowed (Debug-level
        /// logged) so an offline laptop never sees a noisy error toast.
        /// </summary>
        public async Task RunBackgroundUpdateCheckAsync(CancellationToken ct)
        {
            if (_updateService == null) return;

            try
            {
                var result = await _updateService.CheckForUpdatesAsync(_updateOptions, ct).ConfigureAwait(true);
                LastUpdateCheckResult = result;

                if (result.Status == UpdateStatus.UpdateAvailable)
                {
                    UpdateCommitsBehind = result.CommitsBehind;
                    if (result.Provider == UpdateProviderKind.PackagedRelease)
                    {
                        var channel = string.IsNullOrWhiteSpace(result.Channel)
                            ? "the installed channel"
                            : result.Channel;
                        UpdateChipTooltip =
                            $"Version {result.TargetVersion} is available on {channel}.";
                    }
                    else
                    {
                        var branch = string.IsNullOrWhiteSpace(result.ConfiguredBranch)
                            ? "origin"
                            : result.ConfiguredBranch;
                        UpdateChipTooltip =
                            $"You are {result.CommitsBehind} commit(s) behind {branch}.";
                    }
                    IsUpdateAvailable = true;
                }
                else
                {
                    UpdateCommitsBehind = 0;
                    UpdateChipTooltip = result.Message;
                    IsUpdateAvailable = false;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("Update", "Background update check failed: " + ex.Message);
                IsUpdateAvailable = false;
            }
        }

        public void RegisterProject(ProjectRegistrationRequest request)
        {
            var result = _service.RegisterProject(request);
            StatusMessage = result.Message;
            if (!result.Success)
            {
                return;
            }

            Load();
            ApplyProjectView(result.ProjectId);
        }

        public void RemoveSelectedProject()
        {
            var result = _service.RemoveProject(GetSelectedRef());
            StatusMessage = result.Message;
            if (result.Success)
            {
                Load();
            }
        }

        public ProjectRegistrationRequest BuildEditRequest()
        {
            var projectRef = GetSelectedRef();
            if (projectRef == null)
            {
                return null;
            }

            var project = _service.GetProjectDefinition(projectRef);
            if (project == null)
            {
                return null;
            }

            // Editing an existing project legitimately updates the portfolio
            // entry — the helper sets AllowOverwrite so the duplicate-id guard
            // doesn't reject the round-trip.
            return BuildRequestFromDefinition(project, projectRef.Path);
        }

        /// <summary>
        /// Round-trips an existing project definition into a registration
        /// request (AllowOverwrite). LaunchEnvironment stays null so the
        /// registration service preserves the project's current choice.
        /// </summary>
        private static ProjectRegistrationRequest BuildRequestFromDefinition(ProjectDefinition project, string sourcePath)
        {
            return new ProjectRegistrationRequest
            {
                ProjectId = project.Id,
                SourcePath = sourcePath,
                DisplayName = project.DisplayName,
                Summary = project.Summary,
                LifecycleState = project.LifecycleState,
                LocalPath = project.Locations == null ? string.Empty : project.Locations.LocalPath,
                SshTarget = project.Locations == null ? string.Empty : project.Locations.SshTarget,
                GitHubUrl = project.Launch == null ? string.Empty : project.Launch.GitHub,
                AdoUrl = project.Launch == null ? string.Empty : project.Launch.Ado,
                RemoteUrl = project.Locations == null ? string.Empty : project.Locations.RemoteUrl,
                Group = project.Group,
                AllowOverwrite = true
            };
        }

        /// <summary>
        /// Reassigns a project to a group (folder) by rewriting its project.yml,
        /// preserving all other metadata. Empty/"Ungrouped" clears the folder.
        /// Reloads the portfolio so the grouped view updates.
        /// </summary>
        public void MoveProjectToGroup(ProjectOverview project, string group)
        {
            if (project == null) return;

            var def = _service.GetProjectDefinition(new ProjectRef { Id = project.Id, Path = project.SourcePath });
            if (def == null)
            {
                StatusMessage = "Could not load project to move.";
                return;
            }

            var normalized = string.IsNullOrWhiteSpace(group) || string.Equals(group, "Ungrouped", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : group.Trim();

            var request = BuildRequestFromDefinition(def, project.SourcePath);
            request.Group = normalized;

            var result = _service.RegisterProject(request);
            StatusMessage = result.Success
                ? project.DisplayName + " → " + (normalized.Length == 0 ? "Ungrouped" : normalized)
                : result.Message;
            if (result.Success)
            {
                Load();
                ApplyProjectView(def.Id);
            }
        }

        private CancellationTokenSource _seedCts;
        private RepoState? _stateFilter;
        private readonly GroupCollapseStore _groupCollapse = new GroupCollapseStore();
        private HashSet<string> _collapsedGroups;

        /// <summary>Distinct group names in the portfolio (excludes Ungrouped), sorted, for the editor combo.</summary>
        public IReadOnlyList<string> KnownGroups
        {
            get
            {
                var groups = _allProjects
                    .Select(p => p.Group)
                    .Where(g => !string.IsNullOrWhiteSpace(g) && !string.Equals(g, "Ungrouped", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // "Archive" is a reserved group (local safety-net for forked
                // repos) and must always be offered, even before any project
                // has been moved into it — same as "Ungrouped" is always
                // offered regardless of current membership.
                if (!groups.Any(g => ArchiveGroup.Matches(g)))
                {
                    groups.Add(ArchiveGroup.Name);
                }

                return groups
                    .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        // Ungrouped sorts last; everything else alphabetical.
        private static string GroupSortKey(string group)
        {
            return string.Equals(group, "Ungrouped", StringComparison.OrdinalIgnoreCase)
                ? "\uFFFFUngrouped"
                : (group ?? string.Empty);
        }

        public bool IsGroupCollapsed(string group)
        {
            _collapsedGroups ??= _groupCollapse.Read();
            return group != null && _collapsedGroups.Contains(group);
        }

        public void SetGroupCollapsed(string group, bool collapsed)
        {
            if (string.IsNullOrWhiteSpace(group)) return;
            _collapsedGroups ??= _groupCollapse.Read();
            if (collapsed) _collapsedGroups.Add(group); else _collapsedGroups.Remove(group);
            _groupCollapse.Write(_collapsedGroups);
        }
        private string _lastScanText;

        /// <summary>
        /// One-shot background seed of repo state for LOCAL clones only (never
        /// probes SSH). Runs after first paint; fills in the status lamps
        /// progressively and is cancelled on app exit. SSH/hosted repos stay
        /// strictly on-demand so startup never depends on network reach.
        /// </summary>
        public async Task SeedLocalStatesAsync()
        {
            _seedCts?.Cancel();
            var cts = new CancellationTokenSource();
            _seedCts = cts;
            var ct = cts.Token;

            var targets = _allProjects
                .Where(p => !string.IsNullOrWhiteSpace(p.LocalPath) &&
                            !string.Equals(p.LocalPath, "Not available", StringComparison.OrdinalIgnoreCase))
                .Select(ToProjectRef)
                .ToList();

            foreach (var projectRef in targets)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                ProjectOverview refreshed;
                try
                {
                    refreshed = await Task.Run(() => _service.LoadProject(projectRef, ScanPolicy.LocalOnly), ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // One repo failing to scan must not abort the whole seed.
                    continue;
                }

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (refreshed != null)
                {
                    ApplySeededProject(refreshed);
                }
            }

            RememberScannedOrigins();
            _lastScanText = "last scan " + DateTime.Now.ToString("HH:mm");
            OnPropertyChanged("PortfolioSummaryLine");
        }

        // Scans only record origins in the per-machine cache. Copy any new
        // ones into portfolio.yml so Restore from Git still knows where to
        // clone from after this machine is rebuilt.
        private void RememberScannedOrigins()
        {
            var remembered = _service.RememberScannedOrigins();
            if (remembered > 0)
            {
                AppLogger.Info("Portfolio", $"Saved {remembered} scanned origin URL(s) to portfolio.yml.");
            }
        }

        /// <summary>
        /// Sets <see cref="ProjectOverview.ArchiveStatus"/> from persisted
        /// <see cref="ArchiveRepoState"/> for display. No-ops (leaves it
        /// blank) for any project outside the reserved "Archive" group.
        /// </summary>
        private void ApplyArchiveStatus(ProjectOverview project)
        {
            if (project == null || !ArchiveGroup.Matches(project.Group))
            {
                return;
            }

            if (ArchiveStateStore == null)
            {
                project.ArchiveStatus = "Pending";
                project.ArchiveStatusDetail = string.Empty;
                return;
            }

            var state = ArchiveStateStore.Load(project.Id);
            var isCurrentArchiveRoot = IsCurrentArchiveRoot(project, state);
            project.ArchiveStatus = isCurrentArchiveRoot
                ? DescribeArchiveStatus(state)
                : "Needs sync";
            project.ArchiveStatusDetail = DescribeArchiveStatusDetail(project, state);
            if (isCurrentArchiveRoot && !string.IsNullOrWhiteSpace(state.SourceSelectionNote))
            {
                project.ArchiveStatusDetail = string.IsNullOrWhiteSpace(project.ArchiveStatusDetail)
                    ? state.SourceSelectionNote
                    : project.ArchiveStatusDetail + " " + state.SourceSelectionNote;
            }
        }

        /// <summary>
        /// Longer-form reason behind <see cref="ArchiveStatus"/> for the row
        /// tooltip — in particular the persisted sync error so a per-project
        /// failure's actual cause is visible, not just the generic "Error"
        /// word.
        /// </summary>
        private string DescribeArchiveStatusDetail(ProjectOverview project, ArchiveRepoState state)
        {
            if (!HasConfiguredArchiveRoot(project, state))
            {
                return string.Empty;
            }

            if (!IsCurrentArchiveRoot(project, state))
            {
                return "The archive source clone is missing from the configured archive root.";
            }

            if (state.UpstreamStatus == ArchiveUpstreamStatus.Unavailable)
            {
                return string.IsNullOrWhiteSpace(state.LastError)
                    ? "The upstream remote could not be reached on the last sync attempt."
                    : "The upstream remote could not be reached: " + state.LastError;
            }

            if (HasCurrentSourceSyncFailure(state))
            {
                return state.LastError;
            }

            switch (state.ReleaseStatus)
            {
                case ArchiveReleaseStatus.NotChecked:
                    return "The archive source is present, but its current release has not been checked yet.";
                case ArchiveReleaseStatus.NoCurrentRelease:
                    return "The provider confirmed that this repository has no current release.";
                case ArchiveReleaseStatus.Captured:
                    if (!HasCompleteReleaseCapture(state))
                    {
                        return "The expected current release folder or captured asset is missing locally.";
                    }

                    var capturedAt = state.LastReleaseCapturedUtc.HasValue
                        ? "Archive source and current release captured " +
                          state.LastReleaseCapturedUtc.Value.ToLocalTime().ToString("g") + "."
                        : "Archive source and current release captured locally.";
                    return state.LastReleaseIntegrity == ArchiveReleaseIntegrity.Unverifiable
                        ? capturedAt + " The provider did not supply a checksum."
                        : capturedAt;
                case ArchiveReleaseStatus.Incomplete:
                    return string.IsNullOrWhiteSpace(state.LastReleaseError)
                        ? "The current release lookup or capture did not complete."
                        : state.LastReleaseError;
                case ArchiveReleaseStatus.Unsupported:
                    return string.IsNullOrWhiteSpace(state.LastReleaseError)
                        ? "The remote does not expose a supported release API."
                        : state.LastReleaseError;
            }

            if (!string.IsNullOrWhiteSpace(state.LastError))
            {
                return state.LastError;
            }

            return state.LastSyncedUtc.HasValue
                ? "Last synced " + state.LastSyncedUtc.Value.ToLocalTime().ToString("g") + "."
                : string.Empty;
        }

        private bool IsCurrentArchiveRoot(ProjectOverview project, ArchiveRepoState state)
        {
            if (!HasConfiguredArchiveRoot(project, state))
            {
                return false;
            }

            try
            {
                return Directory.Exists(Path.Combine(state.ArchivePath, ".git"));
            }
            catch
            {
                return false;
            }
        }

        private bool HasConfiguredArchiveRoot(ProjectOverview project, ArchiveRepoState state)
        {
            if (project == null ||
                state == null ||
                string.IsNullOrWhiteSpace(state.ArchivePath) ||
                string.IsNullOrWhiteSpace(ArchiveStorageRootPath))
            {
                return false;
            }

            try
            {
                var projectId = project.Id ?? string.Empty;
                foreach (var invalid in Path.GetInvalidFileNameChars())
                {
                    projectId = projectId.Replace(invalid, '_');
                }

                var expected = Path.GetFullPath(Path.Combine(ArchiveStorageRootPath, projectId));
                return string.Equals(
                    Path.GetFullPath(state.ArchivePath),
                    expected,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string DescribeArchiveStatus(ArchiveRepoState state)
        {
            if (state == null || string.IsNullOrWhiteSpace(state.ArchivePath))
            {
                return "Pending";
            }

            if (state.UpstreamStatus == ArchiveUpstreamStatus.Unavailable)
            {
                return "Upstream unavailable";
            }

            if (HasCurrentSourceSyncFailure(state))
            {
                return "Sync incomplete";
            }

            switch (state.ReleaseStatus)
            {
                case ArchiveReleaseStatus.NotChecked:
                    return "Release unchecked";
                case ArchiveReleaseStatus.NoCurrentRelease:
                    return "No current release";
                case ArchiveReleaseStatus.Captured:
                    if (!HasCompleteReleaseCapture(state))
                    {
                        return "Release missing";
                    }

                    return "Archived";
                case ArchiveReleaseStatus.Incomplete:
                    return "Release incomplete";
                case ArchiveReleaseStatus.Unsupported:
                    return "Release unsupported";
            }

            return "Release unchecked";
        }

        private static bool HasCurrentSourceSyncFailure(ArchiveRepoState state) =>
            state != null &&
            !string.IsNullOrWhiteSpace(state.LastError) &&
            !string.Equals(
                state.LastError,
                state.LastReleaseError,
                StringComparison.Ordinal);

        private static bool HasCompleteReleaseCapture(ArchiveRepoState state)
        {
            if (state == null ||
                state.ReleaseStatus != ArchiveReleaseStatus.Captured ||
                (state.LastReleaseIntegrity != ArchiveReleaseIntegrity.Verified &&
                 state.LastReleaseIntegrity != ArchiveReleaseIntegrity.Unverifiable) ||
                !TryGetSafeArchiveChildPath(state.ArchivePath, "releases", out var releasesRoot) ||
                !TryGetSafeArchiveChildPath(
                    releasesRoot,
                    state.LastReleaseDirectoryName,
                    out var releaseDirectory) ||
                !Directory.Exists(releaseDirectory))
            {
                return false;
            }

            foreach (var assetName in state.LastReleaseAssetNames)
            {
                if (!TryGetSafeArchiveChildPath(releaseDirectory, assetName, out var assetPath) ||
                    !File.Exists(assetPath))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryGetSafeArchiveChildPath(string parent, string childName, out string path)
        {
            path = string.Empty;
            if (string.IsNullOrWhiteSpace(parent) ||
                string.IsNullOrWhiteSpace(childName) ||
                childName.IndexOf(Path.DirectorySeparatorChar) >= 0 ||
                childName.IndexOf(Path.AltDirectorySeparatorChar) >= 0)
            {
                return false;
            }

            try
            {
                var fullParent = Path.GetFullPath(parent)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var candidate = Path.GetFullPath(Path.Combine(fullParent, childName));
                if (!candidate.StartsWith(
                        fullParent + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                path = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Runs a user-requested sync of every Archive-group project against
        /// the one effective global storage root. Every guarded exit (no
        /// service, no root, nothing eligible, or a whole-batch safety
        /// refusal) is surfaced through <see cref="LastArchiveSyncOutcome"/>
        /// / <see cref="ArchiveSyncCompleted"/> and logged — none of them is
        /// a silent no-op. This method's own signature stays <c>Task</c> (no
        /// return value) so existing guarded call-site checks keep matching;
        /// callers that need the result read <see cref="LastArchiveSyncOutcome"/>
        /// immediately after awaiting this call.
        /// </summary>
        public async Task RunArchiveSyncAsync()
        {
            if (ArchiveSyncActive)
            {
                return;
            }

            ArchiveSyncBlockedMessage = null;

            if (ArchiveSyncService == null)
            {
                const string message = "Archive sync is unavailable: the archive sync service is not configured.";
                AppLogger.Warn("Archive", message);
                SetArchiveSyncOutcome(ArchiveSyncOutcome.ServiceUnavailable(message));
                return;
            }

            if (string.IsNullOrWhiteSpace(ArchiveStorageRootPath))
            {
                const string message = "Archive sync is unavailable: no archive storage root is configured.";
                AppLogger.Warn("Archive", message);
                SetArchiveSyncOutcome(ArchiveSyncOutcome.InvalidStorageRoot(message));
                return;
            }

            var targets = _allProjects
                .Where(p => ArchiveGroup.Matches(p.Group) && !string.IsNullOrWhiteSpace(p.RemoteUrl))
                .ToList();

            if (targets.Count == 0)
            {
                const string message = "Archive sync skipped: no Archive-group project has a remote URL to sync.";
                AppLogger.Info("Archive", message);
                SetArchiveSyncOutcome(ArchiveSyncOutcome.NoEligibleTargets(message));
                return;
            }

            var workingSourceInventory = RefreshArchiveWorkingSourceInventory();
            var safetyRequest = new ArchiveSyncSafetyRequest(
                ArchiveStorageRootPath,
                workingSourceInventory);
            var safety = ArchiveSyncSafetyService?.ValidateSafety(safetyRequest);
            if (safety == null || !safety.IsSafe)
            {
                ArchiveSyncProgressPercent = 0;
                ArchiveSyncStatusText = safety == null
                    ? "Archive sync blocked: safety preflight is unavailable."
                    : "Archive sync blocked: " + safety.Message;
                AppLogger.Warn("Archive", ArchiveSyncStatusText);
                ArchiveSyncBlockedMessage = ArchiveSyncStatusText;
                var blockedProjectIds = MarkArchiveTargetsBlocked(targets, ArchiveSyncStatusText);
                SetArchiveSyncOutcome(ArchiveSyncOutcome.Blocked(ArchiveSyncStatusText, blockedProjectIds));
                return;
            }

            ArchiveSyncActive = true;
            var succeeded = 0;
            var failed = 0;
            var noCurrentRelease = 0;
            var upstreamUnavailable = 0;
            var failures = new List<ArchiveSyncFailureDetail>();

            try
            {
                for (var i = 0; i < targets.Count; i++)
                {
                    var project = targets[i];
                    ArchiveSyncProgressPercent = targets.Count == 0 ? 0 : (i * 100.0) / targets.Count;
                    ArchiveSyncStatusText = $"Archiving {i + 1}/{targets.Count} \u2014 {project.DisplayName ?? project.Id}";

                    var progress = new Progress<string>(message =>
                    {
                        ArchiveSyncStatusText = $"{project.DisplayName ?? project.Id}: {message}";
                    });

                    var request = new ArchiveSyncRequest(
                        project.Id,
                        project.RemoteUrl,
                        ArchiveStorageRootPath,
                        workingSourceInventory);

                    string failureReason = null;
                    // True only for the "succeeded but incomplete release"
                    // branch below, where the reloaded state is this very
                    // attempt's fresh result — never for a Failed result or a
                    // thrown exception, where the engine may not have
                    // persisted anything for this attempt at all.
                    var failureReasonConfirmedCurrent = false;

                    try
                    {
                        var result = await ArchiveSyncService.SyncAsync(request, progress, CancellationToken.None);
                        if (result.Status == ArchiveSyncStatus.UpstreamUnavailable)
                        {
                            upstreamUnavailable++;
                            failed++;
                            failureReason = string.IsNullOrWhiteSpace(result.Message)
                                ? "The upstream remote is unavailable."
                                : result.Message;
                            failures.Add(new ArchiveSyncFailureDetail(
                                project.Id,
                                project.DisplayName ?? project.Id,
                                failureReason));
                            AppLogger.Warn(
                                "Archive",
                                "Upstream unavailable for '" + (project.DisplayName ?? project.Id) +
                                "' (" + project.Id + "): " + failureReason);
                        }
                        else if (result.Status == ArchiveSyncStatus.Succeeded)
                        {
                            var state = ArchiveStateStore?.Load(project.Id);
                            if (IsCurrentArchiveRoot(project, state) &&
                                state.ReleaseStatus == ArchiveReleaseStatus.Captured &&
                                HasCompleteReleaseCapture(state))
                            {
                                succeeded++;
                            }
                            else if (IsCurrentArchiveRoot(project, state) &&
                                     state.ReleaseStatus == ArchiveReleaseStatus.NoCurrentRelease)
                            {
                                noCurrentRelease++;
                            }
                            else
                            {
                                failed++;
                                failureReason = "Archive source synced, but the current release is not completely archived.";
                                failureReasonConfirmedCurrent = true;
                                failures.Add(new ArchiveSyncFailureDetail(
                                    project.Id,
                                    project.DisplayName ?? project.Id,
                                    failureReason));
                                AppLogger.Warn(
                                    "Archive",
                                    "Sync completed without a complete release archive for '" +
                                    (project.DisplayName ?? project.Id) + "' (" + project.Id + ").");
                            }
                        }
                        else
                        {
                            failed++;
                            failureReason = string.IsNullOrWhiteSpace(result.Message)
                                ? "Archive sync failed for an unspecified reason."
                                : result.Message;
                            failures.Add(new ArchiveSyncFailureDetail(project.Id, project.DisplayName ?? project.Id, failureReason));
                            AppLogger.Warn(
                                "Archive",
                                "Sync failed for '" + (project.DisplayName ?? project.Id) + "' (" + project.Id + "): " + failureReason);
                        }
                    }
                    catch (Exception ex)
                    {
                        // One repo failing to archive must not abort the rest of the pass,
                        // but the cause must not be swallowed either.
                        failed++;
                        failureReason = ex.Message;
                        failures.Add(new ArchiveSyncFailureDetail(project.Id, project.DisplayName ?? project.Id, failureReason));
                        AppLogger.Error(
                            "Archive",
                            "Sync threw for '" + (project.DisplayName ?? project.Id) + "' (" + project.Id + ")",
                            ex);
                    }
                    finally
                    {
                        // A failure this pass must win over whatever the state
                        // store still has on file (often nothing yet, if the
                        // engine never got to persist) — the row must show
                        // *this* run's actionable reason, not a stale/blank
                        // store-derived "Needs sync".
                        if (failureReason != null)
                        {
                            ApplyFailedSyncResult(project, failureReason, failureReasonConfirmedCurrent);
                        }
                        else
                        {
                            ApplySeededProject(project);
                        }
                    }
                }
            }
            finally
            {
                ArchiveSyncProgressPercent = 100;
                ArchiveSyncStatusText = DescribeArchiveSyncCompletion(
                    succeeded,
                    noCurrentRelease,
                    upstreamUnavailable,
                    failed,
                    failures);
                ArchiveSyncActive = false;
                SetArchiveSyncOutcome(ArchiveSyncOutcome.Completed(
                    succeeded + noCurrentRelease,
                    failed,
                    failures,
                    ArchiveSyncStatusText));
            }
        }

        private static string DescribeArchiveSyncCompletion(
            int releasesArchived,
            int noCurrentRelease,
            int upstreamUnavailable,
            int failed,
            IReadOnlyList<ArchiveSyncFailureDetail> failures)
        {
            var parts = new List<string>();
            if (releasesArchived > 0)
            {
                parts.Add(releasesArchived + " source+release archived");
            }

            if (noCurrentRelease > 0)
            {
                parts.Add(noCurrentRelease + " source archived (no current release)");
            }

            if (upstreamUnavailable > 0)
            {
                parts.Add(upstreamUnavailable + " upstream unavailable");
            }

            if (failed > 0)
            {
                parts.Add(failed + " failed");
            }

            if (parts.Count == 0)
            {
                parts.Add("no complete archive");
            }

            var message = "Archive sync complete \u2014 " + string.Join(", ", parts);
            return failed == 0
                ? message
                : message + ": " + string.Join("; ", failures.Select(f => f.Reason));
        }

        private void SetArchiveSyncOutcome(ArchiveSyncOutcome outcome)
        {
            LastArchiveSyncOutcome = outcome;
            ArchiveSyncCompleted?.Invoke(this, outcome);
        }

        /// <summary>
        /// Clears a stale whole-batch "Blocked" signal left over from a
        /// previous <see cref="RunArchiveSyncAsync"/> refusal, on a fresh
        /// portfolio reload of this same <see cref="MainViewModel"/> instance
        /// — per-row status already recomputes correctly from the store on
        /// reload, but the VM-level <see cref="ArchiveSyncBlockedMessage"/> /
        /// <see cref="LastArchiveSyncOutcome"/> / footer text otherwise
        /// survive untouched (they are not row state). A reload is not an
        /// outcome of a user-requested sync, so this never raises
        /// <see cref="ArchiveSyncCompleted"/>. No-ops while a sync is
        /// actively running so it never stomps on live progress.
        /// </summary>
        private void ClearStaleArchiveSyncBlockSignal()
        {
            if (ArchiveSyncActive)
            {
                return;
            }

            ArchiveSyncBlockedMessage = null;

            if (LastArchiveSyncOutcome != null && LastArchiveSyncOutcome.Kind == ArchiveSyncOutcomeKind.Blocked)
            {
                LastArchiveSyncOutcome = null;
            }

            if (!string.IsNullOrEmpty(ArchiveSyncStatusText) &&
                ArchiveSyncStatusText.IndexOf("Archive sync blocked:", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                ArchiveSyncStatusText = string.Empty;
            }
        }

        /// <summary>
        /// Marks every targeted Archive-group project "Blocked" for display
        /// only — no archive state is persisted and nothing is moved or
        /// synced. The next successful sync pass (or a fresh portfolio load)
        /// overwrites this with the real, store-backed status.
        /// </summary>
        private IReadOnlyList<string> MarkArchiveTargetsBlocked(IReadOnlyList<ProjectOverview> targets, string reason)
        {
            var blockedProjectIds = new List<string>();
            foreach (var project in targets)
            {
                if (project == null)
                {
                    continue;
                }

                project.ArchiveStatus = "Blocked";
                project.ArchiveStatusDetail = reason;
                blockedProjectIds.Add(project.Id);
                RefreshProjectRowDisplay(project);
            }

            RebuildTally();
            return blockedProjectIds;
        }

        private ArchiveWorkingSourceInventory RefreshArchiveWorkingSourceInventory()
        {
            if (ArchiveWorkingSourceInventoryProvider == null)
            {
                return ArchiveWorkingSourceInventory ??
                    global::ControlTower.Core.Models.ArchiveWorkingSourceInventory.Failed(
                        "the registered working-source inventory was not supplied.");
            }

            try
            {
                var inventory = ArchiveWorkingSourceInventoryProvider();
                ArchiveWorkingSourceInventory = inventory ??
                    global::ControlTower.Core.Models.ArchiveWorkingSourceInventory.Failed(
                        "the registered working-source inventory could not be refreshed.");
            }
            catch (Exception ex)
            {
                ArchiveWorkingSourceInventory = global::ControlTower.Core.Models.ArchiveWorkingSourceInventory.Failed(
                    "the registered working-source inventory could not be refreshed: " + ex.Message);
            }

            return ArchiveWorkingSourceInventory;
        }

        private void ApplySeededProject(ProjectOverview refreshed)
        {
            ApplyArchiveStatus(refreshed);
            RefreshProjectRowDisplay(refreshed);
            RebuildTally();
        }

        /// <summary>
        /// Marks one project "Error" for THIS pass's actual failure reason —
        /// used instead of <see cref="ApplySeededProject"/> when a per-project
        /// sync failed or threw, so the row shows the real, actionable cause
        /// rather than whatever (often still blank/"Needs sync") the state
        /// store has on file if the engine never got to persist anything.
        /// No archive state is written here either; this is the same
        /// ephemeral, display-only marking <see cref="MarkArchiveTargetsBlocked"/>
        /// uses for a whole-batch refusal.
        /// </summary>
        /// <param name="reasonConfirmedCurrent">
        /// True only when the caller already knows the reloaded state is
        /// this very attempt's fresh result (a completed sync whose release
        /// capture came up short) — in that case a release-incomplete/
        /// unsupported state is trusted as-is. Otherwise (an explicit Failed
        /// result or a thrown exception) the engine may not have persisted
        /// anything for this attempt, so a release-incomplete/unsupported
        /// state left over from an earlier attempt is trusted only when its
        /// persisted reason actually is <paramref name="reason"/> — never
        /// displayed in place of a current, different failure such as a
        /// source-sync error the store had no chance to save.
        /// </param>
        private void ApplyFailedSyncResult(ProjectOverview project, string reason, bool reasonConfirmedCurrent)
        {
            if (ArchiveStateStore != null)
            {
                var state = ArchiveStateStore.Load(project.Id);
                if (IsCurrentArchiveRoot(project, state) &&
                    (state.UpstreamStatus == ArchiveUpstreamStatus.Unavailable ||
                     ((state.ReleaseStatus == ArchiveReleaseStatus.Incomplete ||
                       state.ReleaseStatus == ArchiveReleaseStatus.Unsupported) &&
                      (reasonConfirmedCurrent ||
                       string.Equals(state.LastError, reason, StringComparison.Ordinal) ||
                       string.Equals(state.LastReleaseError, reason, StringComparison.Ordinal)))))
                {
                    project.ArchiveStatus = DescribeArchiveStatus(state);
                    project.ArchiveStatusDetail = DescribeArchiveStatusDetail(project, state);
                    RefreshProjectRowDisplay(project);
                    RebuildTally();
                    return;
                }
            }

            project.ArchiveStatus = "Error";
            project.ArchiveStatusDetail = reason;
            RefreshProjectRowDisplay(project);
            RebuildTally();
        }

        /// <summary>
        /// Swaps <paramref name="project"/> into <see cref="_allProjects"/>
        /// and its matching <see cref="ProjectRow"/>. <see cref="ProjectRow.Project"/>'s
        /// setter always re-notifies — including when the incoming reference
        /// is the very same, already-wrapped instance — so a real sync
        /// result or a whole-batch block that mutates a display field
        /// (ArchiveStatus, ArchiveStatusDetail) on that same instance is
        /// still observed by the row, without disturbing its
        /// checkbox/group/selection state.
        /// </summary>
        private void RefreshProjectRowDisplay(ProjectOverview project)
        {
            for (var i = 0; i < _allProjects.Count; i++)
            {
                if (string.Equals(_allProjects[i].Id, project.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _allProjects[i] = project;
                    break;
                }
            }

            for (var i = 0; i < Projects.Count; i++)
            {
                if (string.Equals(Projects[i].Id, project.Id, StringComparison.OrdinalIgnoreCase))
                {
                    var wasSelected = SelectedProject != null && SelectedProject.Id == project.Id;
                    // Swap the wrapped overview in place so the row keeps its
                    // checkbox/selection state while the lamp and metadata update.
                    Projects[i].Project = project;
                    if (wasSelected)
                    {
                        SelectedProject = project;
                    }
                    break;
                }
            }
        }

        /// <summary>Cancels any in-flight background seed (called on app exit).</summary>
        public void CancelBackgroundWork()
        {
            _seedCts?.Cancel();
        }

        private void RefreshSelected()
        {
            var projectRef = GetSelectedRef();
            if (projectRef == null)
            {
                StatusMessage = "No project selected";
                return;
            }

            // Soft cache: show whatever we already have for this project from
            // the cheap initial scan immediately, then fetch fresh data on a
            // background thread. The user clicks → sees the page with cached
            // git/origin/branch instantly. The pane then quietly updates a
            // moment later when the SSH/git scan completes.
            var generation = Interlocked.Increment(ref _refreshGeneration);
            var projectId = projectRef.Id;

            StatusMessage = "Refreshing " + projectId + "...";

            var dispatcher = Application.Current?.Dispatcher;
            Task.Run(() =>
            {
                try
                {
                    var refreshed = _service.LoadProject(projectRef, true);

                    void Apply()
                    {
                        // Drop stale results — user clicked another project after
                        // we started, or hit Refresh again with a newer generation.
                        if (generation != Volatile.Read(ref _refreshGeneration))
                        {
                            return;
                        }

                        var idx = -1;
                        for (var i = 0; i < _allProjects.Count; i++)
                        {
                            if (string.Equals(_allProjects[i].Id, refreshed.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                idx = i;
                                break;
                            }
                        }
                        if (idx >= 0)
                        {
                            _allProjects[idx] = refreshed;
                        }
                        // If not found, do NOT add — a refresh should always
                        // find the tracked entry; adding would create a phantom.

                        ApplyProjectView(refreshed.Id);

                        StatusMessage = string.IsNullOrWhiteSpace(refreshed.StatusLine)
                            ? "Ready"
                            : refreshed.StatusLine;
                    }

                    if (dispatcher != null && !dispatcher.CheckAccess())
                    {
                        dispatcher.Invoke(Apply);
                    }
                    else
                    {
                        Apply();
                    }
                }
                catch (Exception ex)
                {
                    var msg = "Refresh failed: " + ex.Message;
                    if (dispatcher != null && !dispatcher.CheckAccess())
                    {
                        dispatcher.Invoke(() => StatusMessage = msg);
                    }
                    else
                    {
                        StatusMessage = msg;
                    }
                }
            });
        }

        private void OpenCode()
        {
            Launch(LaunchTargetKind.Code);
        }

        private void OpenCodeAdmin()
        {
            // Latch before launching so the regular Open Code button is greyed
            // out even if the user dismisses the UAC prompt — the moment we
            // attempt an elevated launch this session is committed to the
            // RunAs Admin path (VS Code will refuse a mixed-elevation start
            // once any elevated instance comes up). This sidesteps the
            // confusing "It is not possible to run this software with
            // elevated privileges" error users would otherwise hit on the
            // second project.
            if (!_codeAdminLatched)
            {
                _codeAdminLatched = true;
                OnPropertyChanged("CanOpenCodeNormal");
                OnPropertyChanged("OpenCodeDisabledTooltip");
            }

            Launch(LaunchTargetKind.CodeAdmin);
        }

        private void OpenGitHub()
        {
            Launch(LaunchTargetKind.GitHub);
        }

        private void OpenRemote()
        {
            Launch(LaunchTargetKind.RemoteCode);
        }

        private void OpenAdo()
        {
            Launch(LaunchTargetKind.Ado);
        }

        private void OpenPlan()
        {
            Launch(LaunchTargetKind.Plan);
        }

        // M-03: View-log surface in the status bar. Opens today's log file
        // in the user's default text viewer, or the log folder when the
        // file hasn't been written yet. Routes through IShellLauncher so
        // we never reach Process.Start directly (test-seam pattern).
        private void ViewLog()
        {
            try
            {
                var target = LogOpenTarget.Resolve();
                if (string.IsNullOrWhiteSpace(target))
                {
                    StatusMessage = "Log location unavailable.";
                    return;
                }

                // Ensure the folder exists even when the file does not — opening
                // a missing path otherwise surfaces a confusing shell error.
                try
                {
                    System.IO.Directory.CreateDirectory(AppLogger.LogFolder);
                }
                catch
                {
                    // Best-effort; the shell error (if any) is still preferable
                    // to crashing here.
                }

                _shellLauncher.Open(target);
            }
            catch (Exception ex)
            {
                StatusMessage = "Could not open log: " + ex.Message;
            }
        }

        private async void Launch(ProjectOverview project, LaunchTargetKind kind)
        {
            if (project == null)
            {
                StatusMessage = "No project";
                return;
            }

            await LaunchAsync(new ProjectRef { Id = project.Id, Path = project.SourcePath }, kind, null);
        }

        private static bool RowHasLocal(ProjectOverview p)
        {
            return p != null && !string.IsNullOrWhiteSpace(p.LocalPath) &&
                   !string.Equals(p.LocalPath, "Not available", StringComparison.OrdinalIgnoreCase);
        }

        private static bool RowHasSsh(ProjectOverview p)
        {
            return p != null && !string.IsNullOrWhiteSpace(p.SshTarget) &&
                   !string.Equals(p.SshTarget, "Not configured", StringComparison.OrdinalIgnoreCase);
        }

        private async void Launch(LaunchTargetKind kind)
        {
            var projectRef = GetSelectedRef();
            if (projectRef == null)
            {
                StatusMessage = "No project selected";
                return;
            }

            await LaunchAsync(projectRef, kind, null);
        }

        private async Task LaunchAsync(ProjectRef projectRef, LaunchTargetKind kind, string environmentOverride)
        {
            if (IsBusy)
            {
                StatusMessage = "A launch is already in progress.";
                return;
            }

            IsBusy = true;
            StatusMessage = "Opening project...";
            try
            {
                var result = await Task.Run(() => environmentOverride == null
                    ? _service.Launch(projectRef, kind)
                    : _service.Launch(projectRef, kind, environmentOverride));
                if (!result.Success && result.Issue != null && !string.IsNullOrWhiteSpace(result.Issue.Code))
                {
                    // Show structured code + message verbatim per ADR-004 so the
                    // user sees exactly why a launch was rejected.
                    StatusMessage = "[" + result.Issue.Code + "] " + result.Message;
                }
                else
                {
                    StatusMessage = result.Message;
                }
            }
            catch (Exception ex)
            {
                StatusMessage = "Could not open project: " + ex.Message;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private ProjectRef GetSelectedRef()
        {
            if (SelectedProject == null)
            {
                return null;
            }

            return ToProjectRef(SelectedProject);
        }

        /// <summary>
        /// Reconstructs a <see cref="ProjectRef"/> from a <see cref="ProjectOverview"/>,
        /// preserving canonical portfolio identity (StoreId and Folder) so that subsequent
        /// <c>LoadProject</c> calls stamp the correct identity back on the returned overview.
        /// For derived identity (IsStoreIdentityDerived), StoreId/Folder are cleared so every
        /// refresh re-runs resolution against current project.yml and current stores.
        /// </summary>
        private static ProjectRef ToProjectRef(ProjectOverview overview) =>
            new ProjectRef
            {
                Id = overview.Id,
                Path = overview.SourcePath,
                StoreId = overview.IsStoreIdentityDerived ? string.Empty : (overview.StoreId ?? string.Empty),
                Folder = overview.IsStoreIdentityDerived ? string.Empty : (overview.Folder ?? string.Empty)
            };

        private void ApplyProjectView()
        {
            ApplyProjectView(null);
        }

        private void ApplyProjectView(string preferredProjectId)
        {
            var items = _allProjects.ToList();

            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                var search = SearchText.Trim().ToLowerInvariant();
                items = items.Where(project =>
                        (!string.IsNullOrWhiteSpace(project.DisplayName) && project.DisplayName.ToLowerInvariant().Contains(search)) ||
                        (!string.IsNullOrWhiteSpace(project.RepoLocation) && project.RepoLocation.ToLowerInvariant().Contains(search)) ||
                        (!string.IsNullOrWhiteSpace(project.LocalPath) && project.LocalPath.ToLowerInvariant().Contains(search)) ||
                        (!string.IsNullOrWhiteSpace(project.Branch) && project.Branch.ToLowerInvariant().Contains(search)) ||
                        (!string.IsNullOrWhiteSpace(project.Summary) && project.Summary.ToLowerInvariant().Contains(search)) ||
                        (!string.IsNullOrWhiteSpace(project.WorkspaceMode) && project.WorkspaceMode.ToLowerInvariant().Contains(search)) ||
                        (!string.IsNullOrWhiteSpace(project.RiskSummary) && project.RiskSummary.ToLowerInvariant().Contains(search)))
                    .ToList();
            }

            if (_stateFilter.HasValue)
            {
                items = items.Where(project => project.RepoState == _stateFilter.Value).ToList();
            }

            if (ShowAttentionOnly)
            {
                items = items.Where(NeedsAttention).ToList();
            }

            if (string.Equals(SelectedSortMode, ProjectSortModes.Name))
            {
                items = items.OrderBy(project => project.DisplayName).ToList();
            }
            else if (string.Equals(SelectedSortMode, ProjectSortModes.RecentActivity))
            {
                items = items
                    .OrderBy(project => RankActivity(project.ActivitySummary))
                    .ThenBy(project => RankRisk(project.RiskSummary))
                    .ThenBy(project => project.DisplayName)
                    .ToList();
            }
            else
            {
                items = items
                    .OrderBy(project => RankRisk(project.RiskSummary))
                    .ThenBy(project => RankActivity(project.ActivitySummary))
                    .ThenBy(project => project.DisplayName)
                    .ToList();
            }

            // Group folders: keep groups contiguous + ordered (Ungrouped last),
            // preserving the within-group sort above. OrderBy is stable.
            items = items.OrderBy(project => GroupSortKey(project.Group)).ToList();

            var selectedId = !string.IsNullOrWhiteSpace(preferredProjectId)
                ? preferredProjectId
                : (SelectedProject == null ? string.Empty : SelectedProject.Id);

            Projects.Clear();
            foreach (var item in items)
            {
                Projects.Add(new ProjectRow(item, _selectedIds.Contains(item.Id), OnRowSelectionChanged, ResolveLaunch));
            }

            var match = Projects.FirstOrDefault(row => row.Id == selectedId);
            if (match != null)
            {
                SelectedRow = match;
            }
            else if (Projects.Count > 0)
            {
                SelectedRow = Projects[0];
            }
            else
            {
                SelectedRow = null;
            }

            RebuildTally();
            RaiseSelectionState();
        }

        private void OnRowSelectionChanged(ProjectRow row)
        {
            if (row == null)
            {
                return;
            }

            if (row.IsSelected)
            {
                _selectedIds.Add(row.Id);
            }
            else
            {
                _selectedIds.Remove(row.Id);
            }

            RaiseSelectionState();
        }

        private void RaiseSelectionState()
        {
            OnPropertyChanged("SelectedCount");
            OnPropertyChanged("HasSelection");
            OnPropertyChanged("SelectionSummary");
            OnPropertyChanged("AllVisibleSelected");
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }

        private void ClearSelection()
        {
            foreach (var row in Projects)
            {
                if (row.IsSelected)
                {
                    row.IsSelected = false;
                }
            }

            // Drop any ids that were checked while hidden by the active filter.
            _selectedIds.Clear();
            RaiseSelectionState();
        }

        private const int MaxBulkOpen = 8;

        private void OpenAllSelected()
        {
            var ids = _selectedIds.ToList();
            if (ids.Count == 0)
            {
                StatusMessage = "No projects selected.";
                return;
            }

            if (ids.Count > MaxBulkOpen)
            {
                StatusMessage = "Select " + MaxBulkOpen + " or fewer to open at once (you have " + ids.Count + ").";
                return;
            }

            var opened = 0;
            foreach (var id in ids)
            {
                var project = _allProjects.FirstOrDefault(p => p.Id == id);
                if (project == null)
                {
                    continue;
                }

                var kind = RowHasLocal(project)
                    ? LaunchTargetKind.Code
                    : (RowHasSsh(project) ? LaunchTargetKind.RemoteCode : LaunchTargetKind.Code);
                Launch(project, kind);
                opened++;
            }

            StatusMessage = "Opened " + opened + " project" + (opened == 1 ? string.Empty : "s") + ".";
        }

        /// <summary>
        /// Bulk-refresh the checked projects. Local-only by design (decision
        /// D-04): a bulk action must never fan out into a storm of SSH probes,
        /// so SSH/hosted repos stay strictly on-demand via the single-row Refresh.
        /// </summary>
        public async Task RefreshSelectedManyAsync()
        {
            var ids = _selectedIds.ToList();
            if (ids.Count == 0)
            {
                StatusMessage = "No projects selected.";
                return;
            }

            var targets = _allProjects
                .Where(p => ids.Contains(p.Id) && RowHasLocal(p))
                .Select(ToProjectRef)
                .ToList();

            if (targets.Count == 0)
            {
                StatusMessage = "No local clones among the selected projects.";
                return;
            }

            StatusMessage = "Refreshing " + targets.Count + " selected (local)...";
            foreach (var projectRef in targets)
            {
                ProjectOverview refreshed;
                try
                {
                    refreshed = await Task.Run(() => _service.LoadProject(projectRef, ScanPolicy.LocalOnly));
                }
                catch
                {
                    continue;
                }

                if (refreshed != null)
                {
                    ApplySeededProject(refreshed);
                }
            }

            StatusMessage = "Refreshed " + targets.Count + " selected project" +
                (targets.Count == 1 ? string.Empty : "s") + " (local).";
            RememberScannedOrigins();
            _lastScanText = "last scan " + DateTime.Now.ToString("HH:mm");
            OnPropertyChanged("PortfolioSummaryLine");
        }

        // Display order for the portfolio tally: most-attention first.
        private static readonly RepoState[] TallyOrder =
        {
            RepoState.Attention,
            RepoState.Unavailable,
            RepoState.Diverged,
            RepoState.Behind,
            RepoState.Uncommitted,
            RepoState.Ahead,
            RepoState.Clean,
            RepoState.HostedOnly,
            RepoState.Unknown
        };

        private void FilterByState(PortfolioTallyItem item)
        {
            _stateFilter = (item == null || item.IsAll) ? (RepoState?)null : item.RepoState;
            ApplyProjectView();
        }

        private void RebuildTally()
        {
            var counts = new Dictionary<RepoState, int>();
            foreach (var project in _allProjects)
            {
                counts[project.RepoState] = counts.TryGetValue(project.RepoState, out var c) ? c + 1 : 1;
            }

            Tally.Clear();
            Tally.Add(new PortfolioTallyItem
            {
                IsAll = true,
                Label = "All",
                Count = _allProjects.Count,
                IsActive = !_stateFilter.HasValue
            });
            foreach (var state in TallyOrder)
            {
                if (counts.TryGetValue(state, out var n) && n > 0)
                {
                    Tally.Add(new PortfolioTallyItem
                    {
                        RepoState = state,
                        Count = n,
                        Label = TallyLabel(state),
                        IsActive = _stateFilter.HasValue && _stateFilter.Value == state
                    });
                }
            }

            OnPropertyChanged("PortfolioSummaryLine");
        }

        private static string TallyLabel(RepoState state)
        {
            switch (state)
            {
                case RepoState.Clean: return "Clean";
                case RepoState.Ahead: return "Ahead";
                case RepoState.Behind: return "Behind";
                case RepoState.Diverged: return "Diverged";
                case RepoState.Uncommitted: return "Uncommitted";
                case RepoState.Attention: return "Attention";
                case RepoState.HostedOnly: return "Hosted-only";
                case RepoState.Unavailable: return "Unavailable";
                default: return "Unknown";
            }
        }

        private static bool NeedsAttention(ProjectOverview project)
        {
            var risk = project == null ? string.Empty : project.RiskSummary;
            return !string.Equals(risk, "Healthy") &&
                   !string.Equals(risk, "Local only") &&
                   !string.Equals(risk, "Branch not published");
        }

        private static int RankRisk(string riskSummary)
        {
            if (string.IsNullOrWhiteSpace(riskSummary))
            {
                return 5;
            }

            var value = riskSummary.ToLowerInvariant();
            if (value.Contains("unavailable"))
            {
                return 0;
            }

            if (value.Contains("needs attention"))
            {
                return 1;
            }

            if (value.Contains("stale"))
            {
                return 2;
            }

            if (value.Contains("local only"))
            {
                return 3;
            }

            if (value.Contains("branch not published"))
            {
                return 3;
            }

            if (value.Contains("healthy"))
            {
                return 4;
            }

            return 5;
        }

        private static int RankActivity(string activitySummary)
        {
            if (string.IsNullOrWhiteSpace(activitySummary))
            {
                return 5;
            }

            var value = activitySummary.ToLowerInvariant();
            if (value.Contains("today"))
            {
                return 0;
            }

            if (value.Contains("updated "))
            {
                return 1;
            }

            if (value.Contains("stale"))
            {
                return 3;
            }

            return 2;
        }

    }
}
