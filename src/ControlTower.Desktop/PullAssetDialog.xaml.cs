using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Desktop.ViewModels;

namespace ControlTower.Desktop
{
    public partial class PullAssetDialog : Window
    {
        private readonly LibraryAsset _asset;
        private readonly AssetType _assetType;
        private readonly string _libraryRoot;
        private readonly IAssetTransferService _transferService;
        private readonly ILibraryProvider _libraryProvider;
        private readonly IAuditLogger _auditLogger;

        private AssetPushPlan _currentPlan;
        private readonly ObservableCollection<AssetChangeRow> _rows = new();

        /// <summary>True if the user successfully pulled at least one file.</summary>
        public bool Pulled { get; private set; }

        internal PullAssetDialog(
            LibraryAsset asset,
            AssetType assetType,
            string libraryRoot,
            IAssetTransferService transferService,
            ILibraryProvider libraryProvider,
            IAuditLogger auditLogger,
            IReadOnlyList<AssetProjectChoice> projects)
        {
            InitializeComponent();

            _asset = asset;
            _assetType = assetType;
            _libraryRoot = libraryRoot;
            _transferService = transferService;
            _libraryProvider = libraryProvider;
            _auditLogger = auditLogger;

            AssetSubtitleText.Text = $"{asset.Id}  ·  {asset.TypeId}" +
                (string.IsNullOrWhiteSpace(asset.Version) ? string.Empty : $"  ·  v{asset.Version}");

            ChangesGrid.ItemsSource = _rows;
            UpdateEmptyPreviewVisibility();
            AssetProjectChoice.Populate(ProjectComboBox, projects);
            UpdateResolvedSource();
        }

        private void UpdateEmptyPreviewVisibility()
        {
            var empty = _rows.Count == 0;
            if (EmptyPreview != null)
            {
                EmptyPreview.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            }
            if (ChangesGrid != null)
            {
                ChangesGrid.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private AssetProjectChoice SelectedProject
            => (ProjectComboBox.SelectedItem as ComboBoxItem)?.Tag as AssetProjectChoice;

        private void ProjectComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ClearPreview();
            UpdateResolvedSource();
        }

        private void ClearPreview()
        {
            _currentPlan = null;
            _rows.Clear();
            UpdateEmptyPreviewVisibility();
            ApplyButton.IsEnabled = false;
            ChangeSummaryText.Text = string.Empty;
            StatusText.Text = string.Empty;
        }

        private void UpdateResolvedSource()
        {
            var sourceRoot = SelectedProject?.Root;
            if (string.IsNullOrWhiteSpace(sourceRoot))
            {
                ResolvedSourceText.Text = "Pick a project to resolve the source path.";
                PreviewButton.IsEnabled = false;
                return;
            }

            var targetRel = !string.IsNullOrWhiteSpace(_asset.DefaultTargetOverride)
                ? _asset.DefaultTargetOverride
                : _assetType.DefaultTarget;
            targetRel = (targetRel ?? string.Empty).Replace("{asset_id}", _asset.Id);

            ResolvedSourceText.Text = SelectedProject.IsSsh
                ? sourceRoot + " → " + targetRel + "  (SFTP)"
                : Path.GetFullPath(Path.Combine(sourceRoot, targetRel));
            PreviewButton.IsEnabled = true;
        }

        private void PreviewClick(object sender, RoutedEventArgs e)
        {
            ClearPreview();
            var sourceRoot = SelectedProject?.Root;
            if (string.IsNullOrWhiteSpace(sourceRoot)) return;

            try
            {
                StatusText.Text = SelectedProject.IsSsh
                    ? "Connecting and downloading for diff over SFTP..."
                    : "Diffing...";
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                    () => { }, System.Windows.Threading.DispatcherPriority.Render);
                _currentPlan = _transferService.PreparePull(_asset, _assetType, _libraryRoot, sourceRoot);
            }
            catch (Exception ex)
            {
                StatusText.Text = "Preview failed: " + ex.Message;
                StatusText.Foreground = FindResource("WarningBrush") as System.Windows.Media.Brush ?? StatusText.Foreground;
                return;
            }

            foreach (var change in _currentPlan.Changes.OrderBy(c => c.Kind).ThenBy(c => c.RelativePath))
            {
                _rows.Add(new AssetChangeRow(change, pulling: true));
            }
            UpdateEmptyPreviewVisibility();

            int newCount = _currentPlan.Changes.Count(c => c.Kind == FileChangeKind.New);
            int modCount = _currentPlan.Changes.Count(c => c.Kind == FileChangeKind.Modified);
            int idCount = _currentPlan.Changes.Count(c => c.Kind == FileChangeKind.Identical);
            ChangeSummaryText.Text = $"{newCount} new in project · {modCount} modified · {idCount} identical";

            if (_currentPlan.Warnings.Count > 0)
            {
                StatusText.Text = "Warnings: " + string.Join(" | ", _currentPlan.Warnings);
                StatusText.Foreground = FindResource("WarningBrush") as System.Windows.Media.Brush ?? StatusText.Foreground;
            }
            else
            {
                StatusText.Text = string.Empty;
            }

            ApplyButton.IsEnabled = _currentPlan.Changes.Count > 0;
        }

        private void SelectAllClick(object sender, RoutedEventArgs e)
        {
            foreach (var row in _rows) row.Apply = true;
        }

        private void SelectNoneClick(object sender, RoutedEventArgs e)
        {
            foreach (var row in _rows) row.Apply = false;
        }

        private void ApplyClick(object sender, RoutedEventArgs e)
        {
            if (_currentPlan == null || !ApplyButton.IsEnabled) return;

            foreach (var row in _rows)
            {
                row.Source.Apply = row.Apply;
            }

            ApplyButton.IsEnabled = false;
            StatusText.Text = "Pulling...";
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { }, System.Windows.Threading.DispatcherPriority.Render);

            // ApplyPush copies SourceAbsolutePath -> TargetAbsolutePath. For pull
            // the plan was built with project paths as Source and library paths
            // as Target, so this commits the pull correctly.
            var result = _transferService.ApplyPush(_currentPlan);
            if (result.Success)
            {
                var metadataWarning = string.Empty;
                if (result.FilesWritten > 0)
                {
                    // Stamp asset.yml with today's date so the Library window
                    // reflects that this asset was just synced.
                    try
                    {
                        _libraryProvider.TouchAsset(_libraryRoot, _asset.Id,
                            DateTime.UtcNow, SelectedProject?.Id);
                    }
                    catch (Exception ex)
                    {
                        metadataWarning = " Metadata was not updated: " + ex.Message;
                    }
                    Pulled = true;
                }

                _auditLogger.RecordPush(_libraryRoot, new AuditEntry
                {
                    Asset = _asset.Id,
                    AssetVersion = _asset.Version,
                    Action = "pull",
                    TargetProject = SelectedProject?.Id ?? string.Empty,
                    TargetPath = _asset.AbsoluteRoot,
                    OnUtc = DateTime.UtcNow,
                    FilesWritten = result.FilesWritten,
                    FilesSkipped = result.FilesSkipped,
                });
                StatusText.Text = "Pulled " + result.FilesWritten + " file(s) into library; " +
                                  result.FilesSkipped + " skipped; " + result.FilesIdentical + " identical." + metadataWarning;
                StatusText.Foreground = FindResource(metadataWarning.Length == 0 ? "PositiveBrush" : "WarningBrush")
                    as System.Windows.Media.Brush ?? StatusText.Foreground;
            }
            else
            {
                StatusText.Text = result.Message;
                StatusText.Foreground = FindResource("WarningBrush") as System.Windows.Media.Brush ?? StatusText.Foreground;
            }
        }

        private void CancelClick(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
