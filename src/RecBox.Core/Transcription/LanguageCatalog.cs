using System.Globalization;
using System.Text;

namespace RecBox.Core.Transcription;

/// <summary>
/// Every language Whisper knows, with its English and native name, for the searchable picker on the main screen.
/// The picked set is the language setting: none = Auto, one = that language, two or more = a mixed set ("vi,ja").
/// </summary>
public static class LanguageCatalog
{
    public sealed record Entry(string Code, string English, string Native);

    public static readonly IReadOnlyList<Entry> All = new Entry[]
    {
        new("vi", "Vietnamese", "Tiếng Việt"), new("en", "English", "English"), new("ja", "Japanese", "日本語"),
        new("zh", "Chinese", "中文"), new("ko", "Korean", "한국어"), new("de", "German", "Deutsch"),
        new("es", "Spanish", "Español"), new("ru", "Russian", "Русский"), new("fr", "French", "Français"),
        new("pt", "Portuguese", "Português"), new("tr", "Turkish", "Türkçe"), new("pl", "Polish", "Polski"),
        new("ca", "Catalan", "Català"), new("nl", "Dutch", "Nederlands"), new("ar", "Arabic", "العربية"),
        new("sv", "Swedish", "Svenska"), new("it", "Italian", "Italiano"), new("id", "Indonesian", "Bahasa Indonesia"),
        new("hi", "Hindi", "हिन्दी"), new("fi", "Finnish", "Suomi"), new("he", "Hebrew", "עברית"),
        new("uk", "Ukrainian", "Українська"), new("el", "Greek", "Ελληνικά"), new("ms", "Malay", "Bahasa Melayu"),
        new("cs", "Czech", "Čeština"), new("ro", "Romanian", "Română"), new("da", "Danish", "Dansk"),
        new("hu", "Hungarian", "Magyar"), new("ta", "Tamil", "தமிழ்"), new("no", "Norwegian", "Norsk"),
        new("th", "Thai", "ไทย"), new("ur", "Urdu", "اردو"), new("hr", "Croatian", "Hrvatski"),
        new("bg", "Bulgarian", "Български"), new("lt", "Lithuanian", "Lietuvių"), new("la", "Latin", "Latina"),
        new("mi", "Maori", "Māori"), new("ml", "Malayalam", "മലയാളം"), new("cy", "Welsh", "Cymraeg"),
        new("sk", "Slovak", "Slovenčina"), new("te", "Telugu", "తెలుగు"), new("fa", "Persian", "فارسی"),
        new("lv", "Latvian", "Latviešu"), new("bn", "Bengali", "বাংলা"), new("sr", "Serbian", "Српски"),
        new("az", "Azerbaijani", "Azərbaycan"), new("sl", "Slovenian", "Slovenščina"), new("kn", "Kannada", "ಕನ್ನಡ"),
        new("et", "Estonian", "Eesti"), new("mk", "Macedonian", "Македонски"), new("br", "Breton", "Brezhoneg"),
        new("eu", "Basque", "Euskara"), new("is", "Icelandic", "Íslenska"), new("hy", "Armenian", "Հայերեն"),
        new("ne", "Nepali", "नेपाली"), new("mn", "Mongolian", "Монгол"), new("bs", "Bosnian", "Bosanski"),
        new("kk", "Kazakh", "Қазақ"), new("sq", "Albanian", "Shqip"), new("sw", "Swahili", "Kiswahili"),
        new("gl", "Galician", "Galego"), new("mr", "Marathi", "मराठी"), new("pa", "Punjabi", "ਪੰਜਾਬੀ"),
        new("si", "Sinhala", "සිංහල"), new("km", "Khmer", "ខ្មែរ"), new("sn", "Shona", "chiShona"),
        new("yo", "Yoruba", "Yorùbá"), new("so", "Somali", "Soomaali"), new("af", "Afrikaans", "Afrikaans"),
        new("oc", "Occitan", "Occitan"), new("ka", "Georgian", "ქართული"), new("be", "Belarusian", "Беларуская"),
        new("tg", "Tajik", "Тоҷикӣ"), new("sd", "Sindhi", "سنڌي"), new("gu", "Gujarati", "ગુજરાતી"),
        new("am", "Amharic", "አማርኛ"), new("yi", "Yiddish", "ייִדיש"), new("lo", "Lao", "ລາວ"),
        new("uz", "Uzbek", "Oʻzbek"), new("fo", "Faroese", "Føroyskt"), new("ht", "Haitian Creole", "Kreyòl ayisyen"),
        new("ps", "Pashto", "پښتو"), new("tk", "Turkmen", "Türkmen"), new("nn", "Norwegian Nynorsk", "Nynorsk"),
        new("mt", "Maltese", "Malti"), new("sa", "Sanskrit", "संस्कृतम्"), new("lb", "Luxembourgish", "Lëtzebuergesch"),
        new("my", "Burmese", "မြန်မာ"), new("bo", "Tibetan", "བོད་ཡིག"), new("tl", "Tagalog", "Tagalog"),
        new("mg", "Malagasy", "Malagasy"), new("as", "Assamese", "অসমীয়া"), new("tt", "Tatar", "Татар"),
        new("haw", "Hawaiian", "ʻŌlelo Hawaiʻi"), new("ln", "Lingala", "Lingála"), new("ha", "Hausa", "Hausa"),
        new("ba", "Bashkir", "Башҡорт"), new("jw", "Javanese", "Basa Jawa"), new("su", "Sundanese", "Basa Sunda"),
        new("yue", "Cantonese", "粵語"),
    };

    /// <summary>Lower case without diacritics ("Tiếng Việt" -> "tieng viet"), so a search matches with or without them.</summary>
    public static string Fold(string text)
    {
        var d = (text ?? "").Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant().Trim();
    }

    /// <summary>True when the search is empty or found in the English name, the native name or the code.</summary>
    public static bool Matches(Entry e, string? query)
    {
        var q = Fold(query ?? "");
        return q.Length == 0 || Fold(e.English).Contains(q, StringComparison.Ordinal) || Fold(e.Native).Contains(q, StringComparison.Ordinal)
               || e.Code == q;
    }

    /// <summary>The setting of a picked set: none = Auto, one = that code, more = "a,b" (the first is the main language).</summary>
    public static string ToSpec(IEnumerable<string> codes)
    {
        var list = codes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim().ToLowerInvariant()).Distinct().ToList();
        return list.Count == 0 ? Languages.Auto : string.Join(",", list);
    }

    /// <summary>The picked set of a setting: Auto = none; "vi" = [vi]; "vi+en" (1.3.0 mixed pair) or "vi,ja" = both.</summary>
    public static IReadOnlyList<string> FromSpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec) || Languages.IsAuto(spec)) return Array.Empty<string>();
        return spec.Split(new[] { '+', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToLowerInvariant()).Distinct().ToArray();
    }
}
