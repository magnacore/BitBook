// SPDX-License-Identifier: GPL-3.0-or-later
using System.CommandLine;

// Skeleton: only the built-in --help and --version work. Commands arrive in TODO 4.2.
RootCommand rootCommand = new("BitBook command-line client (pre-release skeleton).");
ParseResult parseResult = rootCommand.Parse(args);
return await parseResult.InvokeAsync().ConfigureAwait(false);
