using System.Text.RegularExpressions;

namespace Amethyst.Utils;

public static class StringUtils
{
    public static string[] SplitStatusString(string status)
    {
        return status?.Split('\n');
    }

    public static string[] SplitStatusStringOrDefault(string status)
    {
        var parts = status?.Split('\n');
        return parts is null || parts.Length < 3
            ? ["The status message was broken!", "E_INVALID_STATUS", "Status message not properly formatted."]
            : parts;
    }

    public static string RemoveBetween(string sourceString, string startTag, string endTag)
    {
        var regex = new Regex($"{Regex.Escape(startTag)}(.*?){Regex.Escape(endTag)}",
            RegexOptions.Singleline);
        return regex.Replace(sourceString, string.Empty);
    }
}
