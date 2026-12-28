using System.Text;

namespace NekoBox.Common;

public static class CommandText
{
    /// <summary>The game's chat box limit.</summary>
    public const int MaxBytes = 500;

    /// <summary>Returns the trimmed command, or null unless it is a single slash command that fits the chat box.</summary>
    public static string? Normalize(string? text)
    {
        var command = text?.Trim();
        if (command is null || command.Length < 2 || command[0] != '/' || char.IsWhiteSpace(command[1]))
        {
            return null;
        }

        return command.Any(char.IsControl) || Encoding.UTF8.GetByteCount(command) > MaxBytes ? null : command;
    }

    /// <summary>The command word, such as "/p" for "/p hello".</summary>
    public static string Name(string command) => command.Split(' ', 2)[0];
}
