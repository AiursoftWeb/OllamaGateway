using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Aiursoft.OllamaGateway.Tests;

[TestClass]
public class LocalizationQualityTests
{
    private static readonly string[] CheckedHtmlTags =
    [
        "<span", "</span>", "<a ", "</a>", "<strong", "</strong>", "<code", "</code>"
    ];

    private static readonly Regex PlaceholderRegex = new(@"\{\d+\}", RegexOptions.Compiled);
    private static readonly Regex KanaRegex = new(@"[\u3040-\u30ff]", RegexOptions.Compiled);
    private static readonly Regex HangulRegex = new(@"[\uac00-\ud7af\u1100-\u11ff\u3130-\u318f]", RegexOptions.Compiled);
    private static readonly Regex CjkRegex = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);
    private static readonly Regex CyrillicRegex = new(@"[\u0400-\u04ff]", RegexOptions.Compiled);
    private static readonly Regex ArabicRegex = new(@"[\u0600-\u06ff]", RegexOptions.Compiled);
    private static readonly Regex ThaiRegex = new(@"[\u0e00-\u0e7f]", RegexOptions.Compiled);
    private static readonly Regex DevanagariRegex = new(@"[\u0900-\u097f]", RegexOptions.Compiled);
    private static readonly Regex GreekRegex = new(@"[\u0370-\u03ff]", RegexOptions.Compiled);
    private static readonly Regex SimplifiedOnlyForJaRegex = new(@"[们这为从个时发对说还给进让无经种题该应驱软网码证统备设启检认闭仅虽并录盘变换义]", RegexOptions.Compiled);
    private static readonly Regex SimplifiedOnlyForTcRegex = new(@"[们这为从个时发对会说还给进让将无经种题该应驱软网码证统备设启检认闭仅虽并录盘装随处键业选础运维职报销态]", RegexOptions.Compiled);
    private static readonly Regex LatinNonLatinMixedRegex = new(
        @"[A-Za-z][\u0370-\u03ff\u0400-\u04ff\u0621-\u064a\u0900-\u0963\u0966-\u097f\u0e00-\u0e7f\u3040-\u30ff\u4e00-\u9fff\uac00-\ud7af]|[\u0370-\u03ff\u0400-\u04ff\u0621-\u064a\u0900-\u0963\u0966-\u097f\u0e00-\u0e7f\u3040-\u30ff\u4e00-\u9fff\uac00-\ud7af][A-Za-z]",
        RegexOptions.Compiled);

    private static readonly Dictionary<string, (Regex Pattern, string Reason)[]> ForbiddenPatternsByCulture = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh-HK"] =
        [
            (new Regex(@"唔|喺|佢|咗|嘅|嘢|睇|搵|畀|點解|冇|係咪|啲|邊個|邊度|乜嘢|仲有|嚟|傾計", RegexOptions.Compiled),
                "Colloquial Cantonese is not allowed in formal zh-HK UI copy")
        ]
    };

    private static string GetWebProjectRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Aiursoft.OllamaGateway");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/Aiursoft.OllamaGateway");
    }

    private static IEnumerable<(string FilePath, string RelativePath, string Culture, List<(string Key, string Value)> Entries)> EnumerateAllResx()
    {
        var resourcesRoot = Path.Combine(GetWebProjectRoot(), "Resources");
        foreach (var file in Directory.GetFiles(resourcesRoot, "*.resx", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileName(file);
            var parts = fileName.Split('.');
            if (parts.Length < 3)
            {
                continue;
            }

            var culture = parts[^2];
            var relativePath = Path.GetRelativePath(resourcesRoot, file);
            var doc = XDocument.Load(file);
            var entries = doc.Descendants("data")
                .Select(d => (Key: d.Attribute("name")?.Value ?? string.Empty, Value: d.Element("value")?.Value ?? string.Empty))
                .Where(e => !string.IsNullOrEmpty(e.Key) && !string.IsNullOrEmpty(e.Value))
                .ToList();

            yield return (file, relativePath, culture, entries);
        }
    }

    [TestMethod]
    public void AllResxFilesPreserveFormatPlaceholders()
    {
        var errors = new List<string>();
        foreach (var (_, relativePath, culture, entries) in EnumerateAllResx())
        {
            foreach (var (key, value) in entries)
            {
                var keyPlaceholders = PlaceholderRegex.Matches(key).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var valuePlaceholders = PlaceholderRegex.Matches(value).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
                if (!keyPlaceholders.SequenceEqual(valuePlaceholders))
                {
                    errors.Add($"{relativePath} [{culture}]: placeholder mismatch in '{key}' => '{value}'");
                }
            }
        }
        Assert.IsEmpty(errors, "Placeholder mismatches found:\n" + string.Join("\n", errors.Take(30)));
    }

    [TestMethod]
    public void AllResxFilesPreserveHtmlTags()
    {
        var errors = new List<string>();
        foreach (var (_, relativePath, culture, entries) in EnumerateAllResx())
        {
            foreach (var (key, value) in entries)
            {
                foreach (var tag in CheckedHtmlTags)
                {
                    if (CountOccurrences(key, tag) != CountOccurrences(value, tag))
                    {
                        errors.Add($"{relativePath} [{culture}]: HTML tag '{tag}' count mismatch in '{key}' => '{value}'");
                        break;
                    }
                }
            }
        }
        Assert.IsEmpty(errors, "HTML tag mismatches found:\n" + string.Join("\n", errors.Take(30)));
    }

    [TestMethod]
    public void AllResxFilesHaveNoCrossScriptLeaks()
    {
        var errors = new List<string>();
        foreach (var (_, relativePath, culture, entries) in EnumerateAllResx())
        {
            foreach (var (key, value) in entries)
            {
                if (!culture.Equals("ja-JP", StringComparison.OrdinalIgnoreCase) && KanaRegex.IsMatch(value) && !KanaRegex.IsMatch(key))
                {
                    errors.Add($"{relativePath} [{culture}]: Kana leak in '{key}' => '{value}'");
                }
                if (!culture.Equals("ko-KR", StringComparison.OrdinalIgnoreCase) && HangulRegex.IsMatch(value) && !HangulRegex.IsMatch(key))
                {
                    errors.Add($"{relativePath} [{culture}]: Hangul leak in '{key}' => '{value}'");
                }
                if (culture is not ("zh-CN" or "zh-TW" or "zh-HK" or "ja-JP") && CjkRegex.IsMatch(value) && !CjkRegex.IsMatch(key))
                {
                    errors.Add($"{relativePath} [{culture}]: CJK leak in '{key}' => '{value}'");
                }
                if (culture is not ("ru-RU" or "uk-UA") && CyrillicRegex.IsMatch(value) && !CyrillicRegex.IsMatch(key))
                {
                    errors.Add($"{relativePath} [{culture}]: Cyrillic leak in '{key}' => '{value}'");
                }
                if (!culture.Equals("ar-SA", StringComparison.OrdinalIgnoreCase) && ArabicRegex.IsMatch(value) && !ArabicRegex.IsMatch(key))
                {
                    errors.Add($"{relativePath} [{culture}]: Arabic leak in '{key}' => '{value}'");
                }
                if (!culture.Equals("th-TH", StringComparison.OrdinalIgnoreCase) && ThaiRegex.IsMatch(value) && !ThaiRegex.IsMatch(key))
                {
                    errors.Add($"{relativePath} [{culture}]: Thai leak in '{key}' => '{value}'");
                }
                if (!culture.Equals("hi-IN", StringComparison.OrdinalIgnoreCase) && DevanagariRegex.IsMatch(value) && !DevanagariRegex.IsMatch(key))
                {
                    errors.Add($"{relativePath} [{culture}]: Devanagari leak in '{key}' => '{value}'");
                }
                if (!culture.Equals("el-GR", StringComparison.OrdinalIgnoreCase) && GreekRegex.IsMatch(value) && !GreekRegex.IsMatch(key))
                {
                    errors.Add($"{relativePath} [{culture}]: Greek leak in '{key}' => '{value}'");
                }
                if (culture.Equals("ja-JP", StringComparison.OrdinalIgnoreCase) && SimplifiedOnlyForJaRegex.IsMatch(value))
                {
                    errors.Add($"{relativePath} [{culture}]: Simplified Chinese character in ja-JP '{key}' => '{value}'");
                }
                if (culture is "zh-TW" or "zh-HK" && SimplifiedOnlyForTcRegex.IsMatch(value))
                {
                    errors.Add($"{relativePath} [{culture}]: Simplified Chinese character in '{key}' => '{value}'");
                }
            }
        }
        Assert.IsEmpty(errors, "Cross-script leaks found:\n" + string.Join("\n", errors.Take(30)));
    }

    [TestMethod]
    public void AllResxFilesHaveZeroIntraWordMixedScriptTokens()
    {
        var errors = new List<string>();
        foreach (var (_, relativePath, culture, entries) in EnumerateAllResx())
        {
            if (culture is "zh-CN" or "zh-TW" or "zh-HK" or "ja-JP" or "ko-KR" or "th-TH")
            {
                continue;
            }

            foreach (var (key, value) in entries)
            {
                var cleaned = Regex.Replace(value, @"<[^>]+>|\{\d+\}|https?://\S+", " ");
                if (culture.Equals("ar-SA", StringComparison.OrdinalIgnoreCase))
                {
                    cleaned = Regex.Replace(cleaned, @"(?:^|[\s(\[""'«])(?:ال|[وبفكل])(?=[A-Za-z])", " ");
                }

                foreach (var token in Regex.Split(cleaned, @"[\s/\-—–()\[\]{}<>:;,.!?""'«»]+"))
                {
                    if (LatinNonLatinMixedRegex.IsMatch(token))
                    {
                        errors.Add($"{relativePath} [{culture}]: mixed-script token '{token}' in '{key}' => '{value}'");
                        break;
                    }
                }
            }
        }
        Assert.IsEmpty(errors, "Intra-word mixed-script tokens found:\n" + string.Join("\n", errors.Take(30)));
    }

    [TestMethod]
    public void AllResxFilesRespectForbiddenTranslationPatterns()
    {
        var errors = new List<string>();
        foreach (var (_, relativePath, culture, entries) in EnumerateAllResx())
        {
            if (!ForbiddenPatternsByCulture.TryGetValue(culture, out var rules))
            {
                continue;
            }
            foreach (var (key, value) in entries)
            {
                foreach (var (pattern, reason) in rules)
                {
                    if (pattern.IsMatch(value))
                    {
                        errors.Add($"{relativePath} [{culture}]: {reason} in '{key}' => '{value}'");
                    }
                }
            }
        }
        Assert.IsEmpty(errors, "Forbidden translation patterns found:\n" + string.Join("\n", errors.Take(30)));
    }

    [TestMethod]
    public void AllViewLocalizerKeysHaveNoCaseMismatchInResx()
    {
        var viewsRoot = Path.Combine(GetWebProjectRoot(), "Views");
        var resourcesViewsRoot = Path.Combine(GetWebProjectRoot(), "Resources", "Views");
        var localizerCallRegex = new Regex(@"Localizer\[""([^""]+)""", RegexOptions.Compiled);
        var errors = new List<string>();

        foreach (var viewFile in Directory.GetFiles(viewsRoot, "*.cshtml", SearchOption.AllDirectories))
        {
            var relView = Path.GetRelativePath(viewsRoot, viewFile);
            var zhResx = Path.Combine(resourcesViewsRoot, relView[..^7] + ".zh-CN.resx");
            if (!File.Exists(zhResx))
            {
                continue;
            }

            var doc = XDocument.Load(zhResx);
            var keys = doc.Descendants("data")
                .Select(d => d.Attribute("name")?.Value)
                .Where(k => !string.IsNullOrEmpty(k))
                .Cast<string>()
                .ToHashSet(StringComparer.Ordinal);
            var lowerMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in keys)
            {
                lowerMap.TryAdd(k, k);
            }

            var content = File.ReadAllText(viewFile);
            foreach (Match m in localizerCallRegex.Matches(content))
            {
                var key = m.Groups[1].Value;
                if (!keys.Contains(key) && lowerMap.TryGetValue(key, out var existingKey))
                {
                    errors.Add($"{relView}: Localizer[\"{key}\"] mismatches resx key \"{existingKey}\"");
                }
            }
        }
        Assert.IsEmpty(errors, "Case-mismatched Localizer keys found:\n" + string.Join("\n", errors.Take(30)));
    }

    [TestMethod]
    public void AllViewsDoNotShadowDefaultViewLocalizer()
    {
        var viewsRoot = Path.Combine(GetWebProjectRoot(), "Views");
        var shadowRegex = new Regex(@"@inject\s+I(?:Html|String)Localizer<[^>]+>\s+Localizer\b", RegexOptions.Compiled);
        var errors = new List<string>();

        foreach (var viewFile in Directory.GetFiles(viewsRoot, "*.cshtml", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(viewFile);
            if (shadowRegex.IsMatch(content))
            {
                errors.Add(Path.GetRelativePath(viewsRoot, viewFile));
            }
        }
        Assert.IsEmpty(errors, "Views shadowing default IViewLocalizer Localizer found:\n" + string.Join("\n", errors));
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}
