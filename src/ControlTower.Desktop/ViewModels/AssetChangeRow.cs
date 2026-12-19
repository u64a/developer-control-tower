using ControlTower.Core.Models;

namespace ControlTower.Desktop.ViewModels
{
    internal sealed class AssetChangeRow(FileChange source, bool pulling) : ObservableObject
    {
        private bool _apply = source.Apply;

        public FileChange Source { get; } = source;
        public string RelativePath => Source.RelativePath;
        public string KindLabel => Source.Kind switch
        {
            FileChangeKind.New => pulling ? "+ adopt" : "+ new",
            FileChangeKind.Modified => pulling ? "~ overwrite" : "~ modified",
            FileChangeKind.Identical => "  identical",
            _ => Source.Kind.ToString(),
        };
        public string SourceSizeLabel => FormatSize(Source.SourceSize);
        public string TargetSizeLabel => Source.TargetSize.HasValue ? FormatSize(Source.TargetSize.Value) : "-";

        public bool Apply
        {
            get => _apply;
            set => Set(ref _apply, value);
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            return (bytes / (1024.0 * 1024)).ToString("0.#") + " MB";
        }
    }
}
