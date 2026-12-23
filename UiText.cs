
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

internal static class UiText
{
    internal const string Chinese = "zh-CN";
    internal const string English = "en-US";
    static string language = Chinese;
    static readonly Dictionary<string, (string English, string Chinese)> resources =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal);
    static readonly Dictionary<string, string> englishByChinese =
        new Dictionary<string, string>(StringComparer.Ordinal);

    static UiText()
    {
        using (var stream = typeof(UiText).Assembly.GetManifestResourceStream("UiText.tsv"))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#", StringComparison.Ordinal))
                    continue;
                var parts = line.Split('\t');
                if (parts.Length != 3) throw new InvalidDataException("Invalid UI translation row.");
                resources.Add("Ui." + parts[0], (parts[1], parts[2]));
                if (!englishByChinese.ContainsKey(parts[2])) englishByChinese.Add(parts[2], parts[1]);
            }
        }
    }

    internal static string Language => language;
    internal static CultureInfo Culture => CultureInfo.GetCultureInfo(language);
    internal static bool IsEnglish => language == English;

    internal static void Select(string value) => language = value == English ? English : Chinese;

    internal static string Choose(string english, string chinese) => IsEnglish ? english : chinese;

    internal static string EnglishText(string text) =>
        text != null && englishByChinese.TryGetValue(text, out string english) ? english : text;

    internal static string Text(string text) => IsEnglish ? EnglishText(text) : text;
    internal static string Format(string template, params object[] values) =>
        string.Format(Culture, Text(template), values);

    internal static IEnumerable<KeyValuePair<string, string>> Resources()
    {
        foreach (var entry in resources)
            yield return new KeyValuePair<string, string>(entry.Key, Choose(entry.Value.English, entry.Value.Chinese));
    }
}
