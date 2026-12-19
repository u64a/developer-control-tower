using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.UseCases;

namespace ControlTower.Desktop
{
    public partial class LibraryWindow : Window
    {
        private const int FileBatchSize = 64;

        private readonly ILibraryProvider _libraryProvider;
        private readonly IAssetTransferService _transferService;
        private readonly IAssetCaptureService _captureService;
        private readonly IAuditLogger _auditLogger;
        private readonly ControlTowerService _controlTowerService;
        private readonly string _libraryRoot;
        private readonly IReadOnlyCollection<string> _preselectedProjectIds;
        private readonly ObservableCollection<string> _assetFiles = new();

        private LibraryIndex _index;
        private CancellationTokenSource _fileEnumerationCts;
        private int _loadVersion;

        public LibraryWindow(
            ILibraryProvider libraryProvider,
            IAssetTransferService transferService,
            IAssetCaptureService captureService,
            IAuditLogger auditLogger,
            ControlTowerService controlTowerService,
            string libraryRoot,
            IReadOnlyCollection<string> preselectedProjectIds = null)
        {
            InitializeComponent();

            _libraryProvider = libraryProvider;
            _transferService = transferService;
            _captureService = captureService;
            _auditLogger = auditLogger;
            _controlTowerService = controlTowerService;
            _libraryRoot = libraryRoot;
            _preselectedProjectIds = preselectedProjectIds;

            AssetFilesList.ItemsSource = _assetFiles;
            Loaded += async (_, _) => await LoadLibraryAsync();
            Closed += (_, _) =>
            {
                _loadVersion++;
                _fileEnumerationCts?.Cancel();
            };
        }

        internal async Task LoadLibraryAsync()
        {
            var version = ++_loadVersion;
            _index = null;
            AssetTree.Items.Clear();
            await ShowAssetAsync(null);
            EmptyState.Visibility = Visibility.Collapsed;
            MainContent.Visibility = Visibility.Visible;
            LibraryRootText.ToolTip = null;
            LibraryRootText.Text = string.IsNullOrWhiteSpace(_libraryRoot) ? "No library configured" : _libraryRoot;
            AssetTitleText.Text = "Loading library...";

            LibraryIndex index;
            try
            {
                index = await Task.Run(() => Directory.Exists(_libraryRoot) ? _libraryProvider.LoadLibrary(_libraryRoot) : null);
            }
            catch (Exception ex)
            {
                if (version != _loadVersion) return;
                AssetTitleText.Text = "Library load failed";
                AssetDescriptionText.Text = ex.Message;
                return;
            }

            if (version != _loadVersion) return;
            DisplayLibrary(index);
        }

        private void DisplayLibrary(LibraryIndex index)
        {
            if (index == null)
            {
                AssetTitleText.Text = "Library folder not found";
                AssetDescriptionText.Text = "Configure the library path in Settings.";
                return;
            }

            _index = index;
            if (_index.Issues.Count > 0)
            {
                LibraryRootText.Text =
                    $"{_libraryRoot} | {_index.Issues.Count} library issue{(_index.Issues.Count == 1 ? string.Empty : "s")}";
                LibraryRootText.ToolTip = string.Join(Environment.NewLine, _index.Issues);
            }

            if (_index.Assets.Count == 0)
            {
                AssetTitleText.Text = "No assets";
                AssetDescriptionText.Text = "library.yml has no assets, or the file is missing.";
                if (_index.Issues.Count > 0)
                {
                    EmptyState.Heading = "Library entries blocked";
                    EmptyState.Hint = _index.Issues[0];
                }
                else
                {
                    EmptyState.Heading = "No assets captured yet";
                    EmptyState.Hint = "Capture a folder from a project to add it to the library.";
                }
                EmptyState.Visibility = Visibility.Visible;
                MainContent.Visibility = Visibility.Collapsed;
                return;
            }

            AssetTitleText.Text = "Select an asset";

            foreach (var grp in _index.Assets.GroupBy(a => a.TypeId, StringComparer.OrdinalIgnoreCase)
                                              .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var typeNode = new TreeViewItem
                {
                    Header = grp.Key + "  (" + grp.Count() + ")",
                    IsExpanded = true,
                    Tag = null,
                };
                foreach (var asset in grp.OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase))
                {
                    typeNode.Items.Add(new TreeViewItem { Header = asset.Id, Tag = asset });
                }
                AssetTree.Items.Add(typeNode);
            }
        }

        private LibraryAsset SelectedAsset
            => (AssetTree.SelectedItem as TreeViewItem)?.Tag as LibraryAsset;

        private AssetType ResolveType(LibraryAsset asset)
        {
            if (asset == null || _index == null)
            {
                return null;
            }
            return _index.AssetTypes.FirstOrDefault(
                t => string.Equals(t.Id, asset.TypeId, StringComparison.OrdinalIgnoreCase));
        }

        private async void AssetTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
            => await ShowAssetAsync(SelectedAsset);

        internal async Task ShowAssetAsync(LibraryAsset asset)
        {
            _fileEnumerationCts?.Cancel();
            _assetFiles.Clear();

            if (asset == null)
            {
                AssetTitleText.Text = "Select an asset";
                AssetMetaText.Text = string.Empty;
                AssetDescriptionText.Text = string.Empty;
                PushButton.IsEnabled = false;
                PushManyButton.IsEnabled = false;
                PullButton.IsEnabled = false;
                return;
            }

            AssetTitleText.Text = asset.Id;
            var meta = new List<string> { asset.TypeId };
            if (!string.IsNullOrWhiteSpace(asset.Version)) meta.Add("v" + asset.Version);
            if (!string.IsNullOrWhiteSpace(asset.LastUpdated)) meta.Add("updated " + asset.LastUpdated);
            AssetMetaText.Text = string.Join("  ·  ", meta);

            AssetDescriptionText.Text = string.IsNullOrWhiteSpace(asset.Description)
                ? "(no description)"
                : asset.Description;

            PushButton.IsEnabled = true;
            PushManyButton.IsEnabled = true;
            PullButton.IsEnabled = true;

            using var cts = new CancellationTokenSource();
            _fileEnumerationCts = cts;
            var token = cts.Token;
            try
            {
                await Task.Run(() => StreamPreviewAsync(asset, token), token);
                if (!token.IsCancellationRequested && _assetFiles.Count == 0)
                    _assetFiles.Add("(no files)");
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) _assetFiles.Add("Error: " + ex.Message);
            }
            finally
            {
                if (_fileEnumerationCts == cts) _fileEnumerationCts = null;
            }
        }

        private async Task StreamPreviewAsync(LibraryAsset asset, CancellationToken token)
        {
            // Wait for each UI batch so a large folder cannot flood the dispatcher.
            foreach (var batch in _libraryProvider.EnumerateAssetFiles(_libraryRoot, asset, token).Chunk(FileBatchSize))
            {
                token.ThrowIfCancellationRequested();
                Array.Sort(batch, StringComparer.OrdinalIgnoreCase);
                await Dispatcher.InvokeAsync(() =>
                {
                    foreach (var item in batch) _assetFiles.Add(item);
                }, DispatcherPriority.Background, token);
            }
        }

        private async Task<(AssetProjectChoice[] Projects, LibraryIndex Index)> LoadDialogDataAsync(bool refreshIndex = false)
        {
            var version = _loadVersion;
            IsEnabled = false;
            try
            {
                var data = await Task.Run(() =>
                {
                    var projects = _controlTowerService.LoadProjectDefinitions()
                        .Select(project => new AssetProjectChoice(project)).ToArray();
                    return (projects, refreshIndex ? _libraryProvider.LoadLibrary(_libraryRoot) : null);
                });
                return version == _loadVersion ? data : default;
            }
            catch (Exception ex)
            {
                if (version == _loadVersion) AssetDescriptionText.Text = "Could not load projects: " + ex.Message;
                return default;
            }
            finally
            {
                IsEnabled = true;
            }
        }

        private async void PushClick(object sender, RoutedEventArgs e)
        {
            var asset = SelectedAsset;
            var type = ResolveType(asset);
            if (asset == null || type == null)
            {
                return;
            }

            var (projects, _) = await LoadDialogDataAsync();
            if (projects == null) return;
            var dialog = new PushAssetDialog(
                asset, type, _libraryRoot, _transferService, _auditLogger, projects);
            dialog.Owner = this;
            dialog.ShowDialog();
        }

        private async void PushManyClick(object sender, RoutedEventArgs e)
        {
            var asset = SelectedAsset;
            var type = ResolveType(asset);
            if (asset == null || type == null)
            {
                return;
            }

            var (projects, _) = await LoadDialogDataAsync();
            if (projects == null) return;
            var dialog = new PushToManyDialog(
                asset, type, _libraryRoot, _transferService, _auditLogger, projects,
                _preselectedProjectIds);
            dialog.Owner = this;
            dialog.ShowDialog();
        }

        private async void PullClick(object sender, RoutedEventArgs e)
        {
            var asset = SelectedAsset;
            var type = ResolveType(asset);
            if (asset == null || type == null)
            {
                return;
            }
            var assetIdToReselect = asset.Id;

            var (projects, _) = await LoadDialogDataAsync();
            if (projects == null) return;
            var dialog = new PullAssetDialog(
                asset, type, _libraryRoot, _transferService, _libraryProvider, _auditLogger, projects);
            dialog.Owner = this;
            dialog.ShowDialog();

            // Refresh so the updated last_updated and any new files surface.
            await LoadLibraryAsync();
            ReselectAssetById(assetIdToReselect);
        }

        private void ReselectAssetById(string assetId)
        {
            if (string.IsNullOrWhiteSpace(assetId)) return;
            foreach (var typeNode in AssetTree.Items)
            {
                if (typeNode is not System.Windows.Controls.TreeViewItem tn) continue;
                foreach (var assetNode in tn.Items)
                {
                    if (assetNode is System.Windows.Controls.TreeViewItem an &&
                        an.Tag is LibraryAsset la &&
                        string.Equals(la.Id, assetId, StringComparison.OrdinalIgnoreCase))
                    {
                        tn.IsExpanded = true;
                        an.IsSelected = true;
                        return;
                    }
                }
            }
        }

        private async void CaptureClick(object sender, RoutedEventArgs e)
        {
            var (projects, index) = await LoadDialogDataAsync(refreshIndex: true);
            if (projects == null || index == null) return;
            var dialog = new CaptureAssetDialog(index, _captureService, projects, _libraryRoot);
            dialog.Owner = this;
            if (dialog.ShowDialog() == true && dialog.Captured)
            {
                await LoadLibraryAsync();
            }
        }

        private void CloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
