// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;

namespace BitBook.Cli;

/// <summary>Where the CLI talks to the user: output, errors and input. Tests replace it with a scripted one.</summary>
public interface ITerminal
{
    /// <summary>Normal output.</summary>
    public TextWriter Out { get; }

    /// <summary>Errors and prompts (standard error).</summary>
    public TextWriter Err { get; }

    /// <summary>Asks for a line of text; <see langword="null"/> at the end of input.</summary>
    public string? ReadLine(string prompt);

    /// <summary>Asks for a secret (a passphrase, a recovery phrase), not echoed on a terminal; <see langword="null"/> at the end of input.</summary>
    public string? ReadSecret(string prompt);
}

/// <summary>
/// Writes text to a terminal as text only (TODO 5.43). What friends and plugins write may hold control characters, and a
/// terminal obeys those: they move the cursor over what BitBook wrote, hide lines, change the window's title, or make the
/// terminal type. They're shown as symbols instead; line breaks and tabs stay.
/// </summary>
/// <param name="inner">The terminal.</param>
public sealed class PlainTextWriter(TextWriter inner) : TextWriter
{
    /// <inheritdoc />
    public override Encoding Encoding => inner.Encoding;

    /// <summary><paramref name="text"/> with each control character as a visible symbol.</summary>
    public static string Clean(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.AsSpan().IndexOfAnyInRange('\u0000', '\u001F') < 0 && !text.Any(IsControl) ? text
            : string.Create(text.Length, text, static (to, from) =>
            {
                for (int i = 0; i < from.Length; i++)
                {
                    // A carriage return only as part of a line's end: alone, it goes back over the line.
                    to[i] = !IsControl(from[i]) || (from[i] == '\r' && i + 1 < from.Length && from[i + 1] == '\n') ? from[i]
                        : from[i] < ' ' ? (char)('\u2400' + from[i])
                        : '\uFFFD';
                }
            });
    }

    /// <inheritdoc />
    public override void Write(char value) => inner.Write(Clean(value.ToString()));

    /// <inheritdoc />
    public override void Write(string? value) => inner.Write(Clean(value ?? string.Empty));

    /// <inheritdoc />
    public override void Write(char[] buffer, int index, int count) => inner.Write(Clean(new string(buffer, index, count)));

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<char> buffer) => inner.Write(Clean(buffer.ToString()));

    /// <inheritdoc />
    public override void WriteLine() => inner.WriteLine();

    /// <inheritdoc />
    public override void WriteLine(string? value) => inner.WriteLine(Clean(value ?? string.Empty));

    /// <inheritdoc />
    public override void Flush() => inner.Flush();

    // The two overrides at the end turn the writing direction around, so that text reads as something else.
    private static bool IsControl(char c) => (char.IsControl(c) && c is not ('\n' or '\t')) || c is '\u202D' or '\u202E';
}

/// <summary>The process's console. Prompts go to standard error, so standard output stays clean for scripts.</summary>
public sealed class SystemTerminal : ITerminal
{
    /// <inheritdoc />
    public TextWriter Out { get; } = new PlainTextWriter(Console.Out);

    /// <inheritdoc />
    public TextWriter Err { get; } = new PlainTextWriter(Console.Error);

    /// <inheritdoc />
    public string? ReadLine(string prompt)
    {
        Err.Write(prompt);
        return Console.ReadLine();
    }

    /// <inheritdoc />
    public string? ReadSecret(string prompt)
    {
        Err.Write(prompt);
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine();
        }

        StringBuilder secret = new();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return secret.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (secret.Length > 0)
                {
                    secret.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                secret.Append(key.KeyChar);
            }
        }
    }
}
