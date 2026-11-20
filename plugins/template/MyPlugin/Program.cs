// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Plugins.Sdk;
using MyPlugin;

return await BitBookPlugin.RunAsync(args, new HelloPlugin()).ConfigureAwait(false);
