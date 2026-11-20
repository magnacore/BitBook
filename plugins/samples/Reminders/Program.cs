// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Plugins.Sdk;
using Reminders;

return await BitBookPlugin.RunAsync(args, new RemindersPlugin()).ConfigureAwait(false);
