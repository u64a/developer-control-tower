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
    public partial class PushAssetDialog : Window
    {
        private readonly LibraryAsset _asset;
        private readonly AssetType _assetType;
        private readonly string _libraryRoot;
        private readonly IAssetTransferService _transferService;
        private readonly IAuditLogger _auditLogger;

        private AssetPushPlan _currentPlan;
        private readonly ObservableCollection<AssetChangeRow> _rows = new();

        internal PushAssetDialog(
            LibraryAsset asset,
            AssetType assetType,
            string libraryRoot,
            IAssetTransferService transferService,
            IAuditLogger auditLogger,
            IReadOnlyList<AssetProjectChoice> projects)
        {
            InitializeComponent();

            _asset = asset;
            _assetType = assetType;
            _libraryRoot = libraryRoot;
            _transferService = transferService;
            _auditLogger = auditLogger;

            AssetSubtitleText.Text = $"{asset.Id}  ·  {asset.TypeId}" +
                (string.IsNullOrWhiteSpace(asset.Version) ? string.Empty : $"  ·  v{asset.Version}");

            ChangesGrid.ItemsSource = _rows;
            UpdateEmptyPreviewVisibility();

            AssetProjectChoice.Populate(ProjectComboBox, projects);
            UpdateResolvedTarget();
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
            UpdateResolvedTarget();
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

        private void UpdateResolvedTarget()
        {
            var targetRoot = SelectedProject?.Root;
            if (string.IsNullOrWhiteSpace(targetRoot))
            {
                ResolvedTargetText.Text = "Pick a project to resolve the target path.";
                PreviewButton.IsEnabled = false;
                return;
            }

            var targetRel = !string.IsNullOrWhiteSpace(_asset.DefaultTargetOverride)
                ? _asset.DefaultTargetOverride
                : _assetType.DefaultTarget;
            targetRel = (targetRel ?? string.Empty).Replace("{asset_id}", _asset.Id);

            // For SSH targets show the host:remotepath shape; for local show the
            // resolved absolute path.
            if (SelectedProject.IsSsh)
            {
                ResolvedTargetText.Text = targetRoot + " → " + targetRel + "  (SFTP)";
            }
            else
            {
                ResolvedTargetText.Text = Path.GetFullPath(Path.Combine(targetRoot, targetRel));
            }
            PreviewButton.IsEnabled = true;
        }

        private void PreviewClick(object sender, RoutedEventArgs e)
        {
            ClearPreview();
            var targetRoot = SelectedProject?.Root;
            if (string.IsNullOrWhiteSpace(targetRoot))
            {
                return;
            }

            try
            {
                StatusText.Text = SelectedProject.IsSsh
                    ? "Connecting and diffing over SFTP..."
                    : "Diffing...";
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                    () => { }, System.Windows.Threading.DispatcherPriority.Render);
                _currentPlan = _transferService.PreparePush(_asset, _assetType, _libraryRoot, targetRoot);
            }
            catch (Exception ex)
            {
                StatusText.Text = "Preview failed: " + ex.Message;
                StatusText.Foreground = FindResource("WarningBrush") as System.Windows.Media.Brush ?? StatusText.Foreground;
                return;
            }

            foreach (var change in _currentPlan.Changes.OrderBy(c => c.Kind).ThenBy(c => c.RelativePath))
            {
                _rows.Add(new AssetChangeRow(change, pulling: false));
            }
            UpdateEmptyPreviewVisibility();

            int newCount = _currentPlan.Changes.Count(c => c.Kind == FileChangeKind.New);
            int modCount = _currentPlan.Changes.Count(c => c.Kind == FileChangeKind.Modified);
            int idCount = _currentPlan.Changes.Count(c => c.Kind == FileChangeKind.Identical);

            ChangeSummaryText.Text = $"{newCount} new · {modCount} modified · {idCount} identical";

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
            if (_currentPlan == null || !ApplyButton.IsEnabled)
            {
                return;
            }

            // Sync row Apply state back into the plan.
            foreach (var row in _rows)
            {
                row.Source.Apply = row.Apply;
            }

            ApplyButton.IsEnabled = false;
            StatusText.Text = SelectedProject.IsSsh ? "Uploading over SFTP..." : "Applying...";
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { }, System.Windows.Threading.DispatcherPriority.Render);

            var result = _transferService.ApplyPush(_currentPlan);
            if (result.Success)
            {
                _auditLogger.RecordPush(_libraryRoot, new AuditEntry
                {
                    Asset = _asset.Id,
                    AssetVersion = _asset.Version,
                    Action = "push",
                    TargetProject = SelectedProject?.Id ?? string.Empty,
                    TargetPath = _currentPlan.ResolvedTargetPath,
                    OnUtc = DateTime.UtcNow,
                    FilesWritten = result.FilesWritten,
                    FilesSkipped = result.FilesSkipped,
                });

                StatusText.Text = result.Message;
                StatusText.Foreground = FindResource("PositiveBrush") as System.Windows.Media.Brush ?? StatusText.Foreground;
                ApplyButton.IsEnabled = false;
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
