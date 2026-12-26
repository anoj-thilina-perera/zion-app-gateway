namespace Zion.AppGateway;

/// <summary>
/// Hides the parts of a path that look like a secret or like personal data. It can't recognize a name or
/// another word, and it hides some harmless parts too.
/// </summary>
public static class PathMask
{
    public const string Hidden = "[hidden]";
    private const int LongestPart = 80;
    private const int LongestPath = 200;
    private const int GuidLength = 36;
    private const int LongestExtension = 5;

    public static string Hide(string path)
    {
        // Every part adds at least its slash, so the ones after these are cut off anyway.
        var masked = string.Join('/', path.Split('/').Take(LongestPath + 2).Select(HidePart));
        if (masked.Length <= LongestPath)
        {
            return masked;
        }

        var end = LongestPath - 1;
        return masked[..(char.IsHighSurrogate(masked[end - 1]) ? end - 1 : end)] + "…";
    }

    private static string HidePart(string part)
    {
        // A caller can encode twice, and then %40 is still there instead of @.
        var text = Uri.UnescapeDataString(part);

        // E-mail addresses, and values such as ;id=5.
        if (text.AsSpan().ContainsAny('@', '=', ';'))
        {
            return Hidden;
        }

        return text.Length > LongestPart || HasLongValue(text) || IsPhoneNumber(text) || HasGuid(text)
            ? Hidden + Extension(text)
            : part;
    }

    /// <summary>
    /// 7 digits in a row, 16 letters and digits with at least one digit, 32 letters, or 24 characters of a
    /// token, which also has - and _, with small and capital letters and digits.
    /// </summary>
    private static bool HasLongValue(string text)
    {
        int digits = 0, word = 0, token = 0;
        bool wordHasDigit = false, small = false, capital = false, digit = false;
        foreach (var c in text)
        {
            digits = char.IsAsciiDigit(c) ? digits + 1 : 0;
            word = char.IsAsciiLetterOrDigit(c) ? word + 1 : 0;
            wordHasDigit = word > 0 && (wordHasDigit || digits > 0);

            token = word > 0 || c is '-' or '_' ? token + 1 : 0;
            small = token > 0 && (small || char.IsAsciiLetterLower(c));
            capital = token > 0 && (capital || char.IsAsciiLetterUpper(c));
            digit = token > 0 && (digit || digits > 0);

            if (digits == 7 || word == 32 || (word >= 16 && wordHasDigit) || (token >= 24 && small && capital && digit))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Identity numbers too. A date has only 8 digits.</summary>
    private static bool IsPhoneNumber(string text) =>
        text.All(c => char.IsAsciiDigit(c) || " +-.()".Contains(c)) && text.Count(char.IsAsciiDigit) >= 9;

    private static bool HasGuid(string text)
    {
        for (var start = 0; start + GuidLength <= text.Length; start++)
        {
            if (Guid.TryParseExact(text.AsSpan(start, GuidLength), "D", out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The extension says what kind of file it was, such as .js.</summary>
    private static string Extension(string text)
    {
        var extension = text[(text.LastIndexOf('.') + 1)..];
        return extension.Length is > 0 and <= LongestExtension && extension.Length < text.Length
            && extension.All(char.IsAsciiLetterOrDigit) && extension.Any(char.IsAsciiLetter)
            ? "." + extension
            : "";
    }
}
