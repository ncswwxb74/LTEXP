using System.Globalization;
using System.Text.Json;

namespace LTEXP.Desktop;

internal static class Ui
{
    private static readonly string LanguageFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LTEXP", "language.txt");
    private static readonly Lazy<Dictionary<string, string>> Chinese = new(() =>
    {
        using var stream = typeof(Ui).Assembly.GetManifestResourceStream("LTEXP.zh-Hans.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    });

    public static string Preference { get; private set; } = ReadPreference();
    private static readonly bool IsChinese = Preference == "zh-Hans" || Preference == "system" &&
        CultureInfo.CurrentUICulture.Name is ("zh" or "zh-Hans" or "zh-CN" or "zh-SG" or "zh-Hans-CN" or "zh-Hans-SG");

    public static string Text(string key)
    {
        if (IsChinese && Chinese.Value.TryGetValue(key, out var text)) return text;
        return key switch
        {
            "ImportIndex" => "Import LTFS index…",
            "OpenManifest" => "Open backup manifest…",
            "OpenHistory" => "Open backup history…",
            "PrepareRestore" => "Prepare restore…",
            "ReadTapeFile" => "Read tape file…",
            "RestoreMedia" => "Restore media…",
            "CancelCopy" => "Cancel Explorer copy",
            "Address" => "Address bar",
            "Search" => "Search this archive",
            "SelectArchive" => "Select an archive",
            "EmptyLibrary" => "Use Open to import an LTFS index or open a backup manifest.",
            "DragExplorer" => "Drag to Explorer",
            "DragRestore" => "Drag to restore target",
            "ChooseTarget" => "Choose restore folder…",
            "NewJob" => "New job",
            "AddQueue" => "Add to queue",
            "JobQueue" => "Job queue",
            "CancelJob" => "Cancel job",
            "QueueAgain" => "Queue again",
            "JobOutput" => "Job output",
            _ => key
        };
    }

    public static string Format(string key, params object?[] args) => string.Format(CultureInfo.CurrentCulture, Text(key), args);

    private static string ReadPreference()
    {
        // Explicit launch override is useful for checking both languages without touching settings.
        var option = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(arg => arg.StartsWith("--ui-language=", StringComparison.Ordinal));
        if (option is "--ui-language=en" or "--ui-language=zh-Hans") return option[("--ui-language=".Length)..];
        try
        {
            var language = File.Exists(LanguageFile) ? File.ReadAllText(LanguageFile).Trim() : "system";
            if (language is "en" or "zh-Hans")
                return language;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return "system";
    }

    public static void SavePreference(string language)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LanguageFile)!);
        File.WriteAllText(LanguageFile, language);
        Preference = language;
    }
}
