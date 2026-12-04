using System.Text;

namespace Dsh.Runtime;

/** Quotes arguments according to Windows CreateProcess / CommandLineToArgvW escaping rules. */
public static class WindowsCommandLine
{
    public static string QuoteArgument(string value, bool alwaysQuote = false)
    {
        if (!alwaysQuote && value.Length != 0 && !value.Any(static c => char.IsWhiteSpace(c) || c == '"'))
            return value;

        var builder = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }
            builder.Append('\\', character == '"' ? slashes * 2 + 1 : slashes).Append(character);
            slashes = 0;
        }
        return builder.Append('\\', slashes * 2).Append('"').ToString();
    }
}
