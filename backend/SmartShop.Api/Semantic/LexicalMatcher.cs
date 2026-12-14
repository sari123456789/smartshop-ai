using System.Text;

namespace SmartShop.Api.Semantic;

/// <summary>
/// Deterministic Hebrew-aware term matching shared by lexical ranking and evidence validation.
/// Two words match when they share a form after removing at most one leading prefix letter
/// (ו/ה/ב/ל/מ/ש/כ) and one common inflection suffix, so "להליכה" matches "הליכה" and "קלות" matches "קל".
/// No search words are special-cased: only function words are ignored.
/// </summary>
public static class LexicalMatcher
{
    private const string PrefixLetters = "והבלמשכ";
    // Written in normalized form (final ם -> מ).
    private static readonly string[] Suffixes = ["יות", "ות", "ימ", "ית", "ה", "י", "ת"];
    // Normalized with Words() so final letters (עם -> עמ) compare like the text they are matched against.
    private static readonly HashSet<string> FunctionWords = new(new[]
    {
        "של", "עם", "את", "על", "גם", "או", "אבל", "מאוד", "יותר", "פחות", "משהו", "דבר", "זה", "זו", "כמו",
        "שיהיה", "שיהיו", "שתהיה", "אני", "רוצה", "מחפש", "מחפשת", "צריך", "צריכה",
        // מילות בקשה ושיח (לא תכונות מוצר): "רק נעליים בבקשה", "תראי לי". "כל" מטופלת בנפרד בזיהוי הכוונה.
        "רק", "לי", "בבקשה", "תראה", "תראי", "הראה", "הראי", "שבקטלוג",
        // מילות חיבור ברשימה ("נעליים וגם חולצות").
        "וגם", "וכן", "the", "a", "an", "and", "or", "for", "with"
    }.SelectMany(Words), StringComparer.Ordinal);

    /// <summary>Lower-cased words with final Hebrew letters normalized; punctuation separates words.</summary>
    public static IReadOnlyList<string> Words(string? text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var raw in (text ?? "").ToLowerInvariant())
        {
            var ch = raw switch { 'ך' => 'כ', 'ם' => 'מ', 'ן' => 'נ', 'ף' => 'פ', 'ץ' => 'צ', _ => raw };
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }
        return words;
    }

    /// <summary>
    /// Words that are not under negation. A negation word (לא, אין, בלי, ללא, אינו...) negates the next
    /// <see cref="NegationWindow"/> words of the same sentence, so "לא נוחות" contributes nothing.
    /// </summary>
    public static IReadOnlyList<string> AffirmedWords(string? text) =>
        Sentences(text).SelectMany(sentence =>
        {
            var words = Words(sentence);
            var negated = NegatedPositions(sentence);
            return words.Where((word, index) => !negated[index] && !NegationWords.Contains(word));
        }).ToArray();

    /// <summary>
    /// True when <paramref name="quote"/> occurs in <paramref name="text"/> (whole words) at least once outside
    /// a negation: "מתאימה להליכה" is not affirmed by "...לא מתאימה להליכה ממושכת".
    /// </summary>
    public static bool IsAffirmedIn(string? text, string quote)
    {
        var needle = Words(quote);
        if (needle.Count == 0 || needle.Any(NegationWords.Contains))
        {
            return false;
        }
        foreach (var sentence in Sentences(text))
        {
            var words = Words(sentence);
            var negated = NegatedPositions(sentence);
            for (var start = 0; start + needle.Count <= words.Count; start++)
            {
                if (needle.Select((word, offset) => words[start + offset] == word).All(equal => equal)
                    && !Enumerable.Range(start, needle.Count).Any(index => negated[index]))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Distinct meaningful words of a preference or query (function words removed).</summary>
    public static IReadOnlyList<string> ContentTerms(string? text) =>
        Words(text).Where(word => word.Length >= 2 && !FunctionWords.Contains(word)).Distinct(StringComparer.Ordinal).ToArray();

    public static bool WordsMatch(string a, string b) => Forms(Normalize(a)).Overlaps(Forms(Normalize(b)));

    private static string Normalize(string word) => Words(word).FirstOrDefault() ?? "";

    /// <summary>True when some word of <paramref name="text"/> matches <paramref name="term"/>.</summary>
    public static bool ContainsTerm(IReadOnlyList<string> textWords, string term)
    {
        var termForms = Forms(Normalize(term));
        return textWords.Any(word => Forms(word).Overlaps(termForms));
    }

    /// <summary>
    /// Share of the query's content terms found in the document, weighted by inverse document frequency
    /// over the candidate set so that words present in every candidate (e.g. the category name) carry little weight.
    /// </summary>
    public static double Score(IReadOnlyList<string> queryTerms, IReadOnlyList<string> documentWords, IReadOnlyDictionary<string, double> idf)
    {
        var total = queryTerms.Sum(term => idf.GetValueOrDefault(term, 1d));
        if (total <= 0)
        {
            return 0;
        }
        return queryTerms.Where(term => ContainsTerm(documentWords, term)).Sum(term => idf.GetValueOrDefault(term, 1d)) / total;
    }

    public static Dictionary<string, double> InverseDocumentFrequency(IReadOnlyList<string> queryTerms, IReadOnlyList<IReadOnlyList<string>> documents)
    {
        var count = documents.Count;
        return queryTerms.ToDictionary(
            term => term,
            term => Math.Log((count + 1d) / (documents.Count(document => ContainsTerm(document, term)) + 1d)) + 1d,
            StringComparer.Ordinal);
    }

    /// <summary>
    /// A quote is evidence for a preference only if it covers EVERY content term of that preference.
    /// "עמיד" therefore does not prove "עמידות למים", and "עור" does not prove "נוחות".
    /// </summary>
    public static bool CoversPreference(string quote, string preference)
    {
        var terms = ContentTerms(preference);
        // Negated words never count: "לא מתאים להליכה ממושכת" does not prove "להליכה ממושכת".
        var quoteWords = AffirmedWords(quote);
        return terms.Count > 0 && terms.All(term => ContainsTerm(quoteWords, term));
    }

    /// <summary>Whitespace- and case-insensitive containment with the same final-letter normalization.</summary>
    public static bool ContainsPhrase(string? text, string phrase)
    {
        var haystack = string.Join(' ', Words(text));
        var needle = string.Join(' ', Words(phrase));
        return needle.Length > 0 && $" {haystack} ".Contains($" {needle} ", StringComparison.Ordinal);
    }

    private const int NegationWindow = 3;

    // Grammatical negation markers (not search terms), normalized like the text.
    private static readonly HashSet<string> NegationWords = new(new[]
    {
        "לא", "אין", "אינו", "אינה", "אינם", "אינן", "בלי", "ללא", "מבלי", "not", "no", "without", "never"
    }.SelectMany(Words), StringComparer.Ordinal);

    private static IEnumerable<string> Sentences(string? text) =>
        (text ?? "").Split(['.', '!', '?', ';', '\n'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// One flag per word of the sentence (same order as Words(sentence)). A comma closes the scope of a
    /// negation: in "לא נעליים, חצאית" only "נעליים" is negated.
    /// </summary>
    private static bool[] NegatedPositions(string sentence)
    {
        var flags = new List<bool>();
        foreach (var clause in sentence.Split(','))
        {
            var words = Words(clause);
            var negated = new bool[words.Count];
            for (var index = 0; index < words.Count; index++)
            {
                if (NegationWords.Contains(words[index]))
                {
                    for (var next = index + 1; next <= Math.Min(index + NegationWindow, words.Count - 1); next++)
                    {
                        negated[next] = true;
                    }
                }
            }
            flags.AddRange(negated);
        }
        return flags.ToArray();
    }

    private static HashSet<string> Forms(string word)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal) { word };
        if (word.Length >= 4 && PrefixLetters.Contains(word[0]))
        {
            forms.Add(word[1..]);
        }
        // Every matching suffix, applied up to twice: "חצאיות" -> "חצאי" (matches "חצאית"),
        // "נעליים" -> "נעלי" -> "נעל" (matches "נעל"). Stems keep at least two letters.
        for (var round = 0; round < 2; round++)
        {
            foreach (var form in forms.ToArray())
            {
                foreach (var suffix in Suffixes)
                {
                    if (form.EndsWith(suffix, StringComparison.Ordinal) && form.Length - suffix.Length >= 2)
                    {
                        forms.Add(form[..^suffix.Length]);
                    }
                }
            }
        }
        return forms;
    }
}
