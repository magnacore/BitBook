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

/// <summary>The process's console. Prompts go to standard error, so standard output stays clean for scripts.</summary>
public sealed class SystemTerminal : ITerminal
{
    /// <inheritdoc />
    public TextWriter Out => Console.Out;

    /// <inheritdoc />
    public TextWriter Err => Console.Error;

    /// <inheritdoc />
    public string? ReadLine(string prompt)
    {
        Console.Error.Write(prompt);
        return Console.ReadLine();
    }

    /// <inheritdoc />
    public string? ReadSecret(string prompt)
    {
        Console.Error.Write(prompt);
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
