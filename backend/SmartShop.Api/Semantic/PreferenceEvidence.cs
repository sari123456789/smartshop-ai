namespace SmartShop.Api.Semantic;

/// <summary>
/// לוגיקת ראיות משותפת (Shared evidence logic) - מקור אחד לשני השלבים:
///  1) בזמן החיפוש (search_products): C# מחשב מראש לכל מוצר אילו העדפות הטקסט שלו תומך בהן,
///     ומעביר זאת ל-Gemini כ"עובדות מאומתות" לניסוח (supportedPreferences / expectedMatch).
///  2) באימות הסופי (FinalResponseValidator): בודקים את הציטוטים שהמודל צירף - באותן פונקציות בדיוק.
/// כך החישוב המוקדם והאימות הסופי לא יכולים "להתפצל" ללוגיקות שונות.
/// </summary>
public static class PreferenceEvidence
{
    public const string Matched = "matched";
    public const string Partial = "partial";
    public const string Unverified = "unverified";

    /// <summary>הציטוט מופיע בטקסט של המוצר הזה עצמו (תיאור או תגית), ולא בתוך שלילה.</summary>
    public static bool IsGroundedIn(string description, IEnumerable<string> tags, string quote) =>
        LexicalMatcher.IsAffirmedIn(description, quote) || tags.Any(tag => LexicalMatcher.IsAffirmedIn(tag, quote));

    /// <summary>הציטוט מכסה את כל מילות התוכן של ההעדפה (בלי מילים שלולות).</summary>
    public static bool Covers(string quote, string preference) => LexicalMatcher.CoversPreference(quote, preference);

    /// <summary>
    /// האם קיים בטקסט של המוצר קטע (תגית או התיאור) שמוכיח את ההעדפה.
    /// זה בדיוק מה שהולידטור יאשר אם המודל יצטט את הקטע הזה.
    /// </summary>
    public static bool IsSupported(string description, IReadOnlyList<string> tags, string preference) =>
        tags.Append(description).Any(text => Covers(text, preference) && IsGroundedIn(description, tags, text));

    /// <summary>דרגת ההתאמה לפי מספר ההעדפות שאומתו מתוך הכלל. null כשאין העדפות.</summary>
    public static string? Grade(int verified, int total) =>
        total == 0 ? null : verified == total ? Matched : verified == 0 ? Unverified : Partial;

    /// <summary>סדר "טיב": matched מעל partial מעל unverified. משמש לזיהוי "הורדת דרגה".</summary>
    public static int Rank(string? grade) => grade switch { Matched => 2, Partial => 1, _ => 0 };
}
