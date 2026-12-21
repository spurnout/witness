using GoatShot.App.Models;

namespace GoatShot.App.Services;

internal static class CaptureLibrary
{
    public static bool IsVideo(CaptureItem item) =>
        item.Kind is CaptureKind.ReplayReceipt or CaptureKind.RecordingGif or CaptureKind.RecordingMp4
            or CaptureKind.AndroidRecording or CaptureKind.TrimmedVideo or CaptureKind.MutedVideo
            or CaptureKind.VolumeAdjustedVideo or CaptureKind.DenoisedVideo or CaptureKind.SpeedAdjustedVideo
            or CaptureKind.CroppedVideo or CaptureKind.ResizedVideo or CaptureKind.CutVideo
            or CaptureKind.MergedVideo or CaptureKind.CompositeVideo or CaptureKind.ForegroundMaskVideo
            or CaptureKind.PersonSegmentationMaskVideo or CaptureKind.BackgroundProcessedVideo
            or CaptureKind.IntroOutroVideo or CaptureKind.SubtitledVideo or CaptureKind.ConvertedVideo ||
        Path.GetExtension(item.FilePath).ToLowerInvariant() is ".gif" or ".mp4" or ".mov" or ".avi" or ".mkv" or ".webm";

    public static bool IsImageFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff";

    public static bool IsScreenshot(CaptureItem item) => !IsVideo(item) && IsImageFile(item.FilePath);

    public static bool MatchesCategory(CaptureItem item, string category) => category switch
    {
        "Screenshots" => IsScreenshot(item),
        "Videos" => IsVideo(item),
        _ => true
    };

    public static IReadOnlyList<CaptureItem> Filter(
        IReadOnlyList<CaptureItem> items, string category, string query, WorkspaceMetadataIndex index)
    {
        IEnumerable<CaptureItem> results = items;
        if (query.Length > 0)
        {
            // Preserve FTS relevance, including OCR hits. Missing files and duplicate
            // records in older indexes must not prevent the rest of the search.
            var byId = new Dictionary<string, CaptureItem>(items.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                byId.TryAdd(item.Id, item);
            }

            var matches = new List<CaptureItem>();
            foreach (var id in index.SearchLibraryIds(query))
            {
                if (byId.Remove(id, out var item))
                {
                    matches.Add(item);
                }
            }

            results = matches.Count > 0 ? matches : items.Where(item =>
                Contains(item.FileName) || Contains(item.Kind.ToString()) || Contains(item.HotkeyProfile) ||
                Contains(item.SourceApp) || Contains(item.SourceWindowTitle) || Contains(item.SourceUrl) ||
                Contains(item.Notes) || Contains(item.OcrText));
        }

        return category == "All"
            ? results as IReadOnlyList<CaptureItem> ?? results.ToList()
            : results.Where(item => MatchesCategory(item, category)).ToList();

        bool Contains(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }
}
