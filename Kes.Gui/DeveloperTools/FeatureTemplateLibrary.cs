using System.IO;
using System.Text.Json;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using Kes.Tasks;

namespace Kes.Gui.DeveloperTools;

/// <summary>
/// The feature templates the program itself matches with (<see cref="ChaosFeatureAssets.GetDefaultPath"/>,
/// the same <see cref="FeatureTemplateCatalog"/> + <see cref="TemplateFeatureMatcher"/> a session creates),
/// so 「找图」 shows whether a program feature is found on a picture and with which confidence.
/// </summary>
public sealed class FeatureTemplateLibrary
{
    /// <summary>Threshold <see cref="TemplateFeatureMatcher"/> uses when the caller passes none (shown as the placeholder).</summary>
    public const double ProgramDefaultThreshold = 0.8;

    private static readonly object SharedGate = new();
    private static Task<FeatureTemplateLibraryLoadResult>? _shared;

    private FeatureTemplateLibrary(string assetPath, FeatureTemplateCatalog catalog)
    {
        AssetPath = assetPath;
        Catalog = catalog;
        Matcher = new TemplateFeatureMatcher(catalog);
        FeatureNames = catalog.FeatureNames
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public string AssetPath { get; }

    public FeatureTemplateCatalog Catalog { get; }

    public IFeatureMatcher Matcher { get; }

    public IReadOnlyList<string> FeatureNames { get; }

    /// <summary>Loads the library once per process on a worker thread; later calls get the same task.</summary>
    public static Task<FeatureTemplateLibraryLoadResult> LoadSharedAsync()
    {
        lock (SharedGate)
        {
            return _shared ??= Task.Run(() => Load(ChaosFeatureAssets.GetDefaultPath()));
        }
    }

    public static FeatureTemplateLibraryLoadResult Load(string assetPath)
    {
        if (!Directory.Exists(assetPath) && !File.Exists(assetPath))
        {
            return new FeatureTemplateLibraryLoadResult(null, $"找不到特征库：{assetPath}");
        }

        try
        {
            var library = new FeatureTemplateLibrary(assetPath, FeatureTemplateCatalog.Load(assetPath));
            return new FeatureTemplateLibraryLoadResult(library, $"特征库：{library.FeatureNames.Count} 个特征 · {assetPath}");
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or InvalidDataException
                                              or JsonException
                                              or ArgumentException
                                              or OpenCvSharp.OpenCVException)
        {
            return new FeatureTemplateLibraryLoadResult(null, $"特征库加载失败：{exception.Message}");
        }
    }
}

/// <param name="Library">Null when loading failed; <paramref name="Message"/> says why.</param>
public sealed record FeatureTemplateLibraryLoadResult(FeatureTemplateLibrary? Library, string Message);
