using SayWhat.Core.Downloads;
using SayWhat.Core.Settings;

namespace SayWhat.Core.Models;

public sealed class ModelFolder
{
    public const string ReferenceDatabaseFile = "reference.db";

    public const string DetectorFile = "lid.176.ftz";

    private const string LiteFolderName = "lite";

    private readonly IReadOnlyList<string> requiredFiles;

    public ModelFolder(string root, IReadOnlyList<string> requiredFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(requiredFiles);
        Root = root;
        this.requiredFiles = requiredFiles;
    }

    public string Root { get; }

    public string ReferenceDatabasePath => Path.Combine(Root, ReferenceDatabaseFile);

    public string DetectorPath => Path.Combine(Root, DetectorFile);

    public static ModelFolder FromSettings(GeneralSettings settings, IReadOnlyList<string> requiredFiles)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var folder = new ModelFolder(settings.ModelFolder, requiredFiles);
        Directory.CreateDirectory(folder.Root);
        return folder;
    }

    public static string RelativePathFor(LanguagePair pair) => $"{LiteFolderName}/{pair.Source}-{pair.Target}";

    public string PathFor(LanguagePair pair) =>
        Path.Combine(Root, LiteFolderName, $"{pair.Source}-{pair.Target}");

    public bool IsComplete(LanguagePair pair)
    {
        var directory = PathFor(pair);
        return Directory.Exists(directory)
            && requiredFiles.All(file => IsChecked(Path.Combine(directory, file)));
    }

    public long SizeOf(LanguagePair pair)
    {
        var directory = PathFor(pair);
        return requiredFiles.Sum(file => new FileInfo(Path.Combine(directory, file)).Length);
    }

    public IReadOnlyList<LanguagePair> CompletePairs()
    {
        var lite = Path.Combine(Root, LiteFolderName);
        if (!Directory.Exists(lite))
        {
            return [];
        }

        var pairs = new List<LanguagePair>();
        foreach (var directory in Directory.EnumerateDirectories(lite))
        {
            var codes = Path.GetFileName(directory).Split('-');
            if (codes.Length == 2 && codes.All(IsLanguageCode))
            {
                var pair = new LanguagePair(codes[0], codes[1]);
                if (IsComplete(pair))
                {
                    pairs.Add(pair);
                }
            }
        }

        return pairs;
    }

    private static bool IsChecked(string path) =>
        File.Exists(path) && !File.Exists(path + DownloadManager.UncheckedSuffix);

    private static bool IsLanguageCode(string code) => code.Length > 0 && code.All(char.IsAsciiLetterLower);
}
