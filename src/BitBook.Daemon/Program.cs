// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Daemon;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<DaemonService>();

using IHost host = builder.Build();
await host.RunAsync().ConfigureAwait(false);
