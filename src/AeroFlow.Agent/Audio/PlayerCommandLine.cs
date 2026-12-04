using System.Text;

namespace AeroFlow.Agent.Audio;

/// <summary>
/// Splits the PlayerCommand template into the program and its arguments. Spaces
/// separate the parts; a part in double or single quotes may contain spaces
/// ("C:\Program Files\ffmpeg\bin\ffplay.exe"). A backslash is an ordinary
/// character, so Windows paths need no escaping. {file} is replaced after the split,
/// so a file path with spaces stays one argument.
/// </summary>
public static class PlayerCommandLine
{
    public const string FilePlaceholder = "{file}";

    public static IReadOnlyList<string> Split(string template)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        var started = false;
        char? quote = null;

        foreach (var character in template)
        {
            if (quote is not null)
            {
                if (character == quote)
                {
                    quote = null;
                }
                else
                {
                    part.Append(character);
                }
            }
            else if (character is '"' or '\'')
            {
                quote = character;
                started = true;
            }
            else if (char.IsWhiteSpace(character))
            {
                if (started)
                {
                    parts.Add(part.ToString());
                    part.Clear();
                    started = false;
                }
            }
            else
            {
                part.Append(character);
                started = true;
            }
        }

        // An unclosed quote runs to the end of the template.
        if (started)
        {
            parts.Add(part.ToString());
        }

        return parts;
    }

    public static IReadOnlyList<string> ForFile(string template, string filePath) =>
        Split(template).Select(part => part.Replace(FilePlaceholder, filePath)).ToList();
}
