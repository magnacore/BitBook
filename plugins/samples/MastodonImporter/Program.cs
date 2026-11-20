// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Plugins.Sdk;
using MastodonImporter;

return await BitBookPlugin.RunAsync(args, new ImporterPlugin()).ConfigureAwait(false);
