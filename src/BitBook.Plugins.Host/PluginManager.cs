// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BitBook.Contracts.Plugin.V1;
using BitBook.Core.Crypto;
using BitBook.Plugins.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace BitBook.Plugins.Host;

/// <summary>What the consent dialog shows before an install (docs/design/plugin-api.md §7.1).</summary>
/// <param name="Manifest">The plugin.</param>
/// <param name="PackageHash">The package file's BLAKE3; the install must name the same.</param>
/// <param name="Signature">Its signature.</param>
/// <param name="Confinement">How it would be confined here.</param>
/// <param name="Installed">The version installed now, if any.</param>
/// <param name="NewPermissions">On an update: what it asks for that the installed version didn't.</param>
public sealed record PluginPreview(PluginManifest Manifest, string PackageHash, SignatureCheck Signature, ConfinementLevel Confinement, InstalledPlugin? Installed, IReadOnlyList<PluginScope> NewPermissions)
{
    /// <summary>
    /// Whether this replaces a plugin with one that may be somebody else's: an id is only a name anyone can use, so only the
    /// same author's signature on both shows that they belong together. It would get the other one's data.
    /// </summary>
    public bool AuthorChanged => PluginManager.IsAnotherAuthor(Installed, Signature);
}

/// <summary>An installed plugin and how it runs.</summary>
/// <param name="Installed">Its registry entry.</param>
/// <param name="Manifest">Its manifest.</param>
/// <param name="State">running, starting, stopped, restarting, disabled.</param>
/// <param name="LastError">What last went wrong, if anything.</param>
public sealed record PluginStatus(InstalledPlugin Installed, PluginManifest Manifest, string State, string? LastError);

/// <summary>A contribution the GUI renders.</summary>
/// <param name="PluginId">Whose.</param>
/// <param name="PluginName">The plugin's name.</param>
/// <param name="Declared">Its placement, id and title.</param>
/// <param name="Tree">Its current tree, or empty until the plugin set one.</param>
public sealed record LiveContribution(string PluginId, string PluginName, PluginContribution Declared, string Tree);

/// <summary>A plugin's timings: crash backoff and limits, health pings, how long a command may take.</summary>
/// <param name="Backoff">The pause before each restart after a crash.</param>
/// <param name="CrashWindow">The window in which <paramref name="MaxCrashes"/> crashes turn a plugin off.</param>
/// <param name="MaxCrashes">How many crashes in the window turn it off.</param>
/// <param name="HealthInterval">How often it's pinged.</param>
/// <param name="HealthTimeout">How long it may leave a ping unanswered before it's killed (a crash).</param>
/// <param name="InvokeTimeout">How long a command may take.</param>
public sealed record PluginTimings(IReadOnlyList<TimeSpan> Backoff, TimeSpan CrashWindow, int MaxCrashes, TimeSpan HealthInterval, TimeSpan HealthTimeout, TimeSpan InvokeTimeout)
{
    /// <summary>docs/design/plugin-api.md §7.3.</summary>
    public static PluginTimings Default { get; } = new([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)], TimeSpan.FromMinutes(10), 3, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30));
}

/// <summary>
/// The plugin host (TODO 4.14, docs/design/plugin-api.md §7): installs after consent, starts each enabled plugin as its
/// own confined process with its own socket, server and token, supervises it (restarts after a crash, turns it off
/// after three crashes in ten minutes; a crash never touches the daemon), and stops them all when the daemon locks.
/// </summary>
public sealed partial class PluginManager : IAsyncDisposable
{
    private readonly PluginStore _store;
    private readonly string _socketDirectory;
    private readonly IPluginBackend _backend;
    private readonly IConfinement _confinement;
    private readonly TimeProvider _clock;
    private readonly ILogger<PluginManager> _logger;
    private readonly PluginTimings _timings;
    private readonly PluginLog _log;
    private readonly string _staging;
    private readonly ConcurrentDictionary<string, RunningPlugin> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginLimits> _limits = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _active;

    /// <summary>Creates the host for a folder; plugins start with <see cref="StartAllAsync"/>.</summary>
    public PluginManager(string folder, string socketDirectory, IPluginBackend backend, IConfinement confinement, TimeProvider clock, ILogger<PluginManager> logger, PluginTimings? timings = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        _store = new PluginStore(folder);
        _socketDirectory = socketDirectory;
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _confinement = confinement ?? throw new ArgumentNullException(nameof(confinement));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timings = timings ?? PluginTimings.Default;
        _log = new PluginLog(Path.Combine(folder, ".local", "logs", "plugins.log"), clock);
        _staging = Path.Combine(folder, ".local", "plugins-staging");
    }

    /// <summary>A plugin was installed, changed state, or changed its UI.</summary>
    public event EventHandler<string>? Changed;

    /// <summary>How plugins are confined here.</summary>
    public ConfinementLevel Confinement => _confinement.Level;

    /// <summary>Reads a package for the consent dialog.</summary>
    /// <exception cref="InvalidOperationException">The package is refused; the message says why.</exception>
    public PluginPreview Preview(string packagePath)
    {
        (PluginPackage package, string hash) = Read(packagePath);
        SignatureCheck signature = PluginSignature.Check(package);
        InstalledPlugin? installed = _store.Find(package.Manifest.Id);
        IReadOnlyList<PluginScope> asked = installed is not null && ManifestOf(installed) is { } old ? old.Permissions : [];
        return new PluginPreview(package.Manifest, hash, signature, _confinement.Level, installed, [.. package.Manifest.Permissions.Where(p => installed is not null && !asked.Contains(p))]);
    }

    /// <summary>
    /// Installs (or updates to) the package the user consented to: the same file (<paramref name="packageHash"/>), the
    /// permissions they granted (a subset of what it asks for), and their extra confirmation where the OS can't confine
    /// it, it's unsigned, or it replaces a plugin that may be another author's. An invalid signature is never installed.
    /// </summary>
    /// <exception cref="InvalidOperationException">Refused; the message says why.</exception>
    public async Task<PluginStatus> InstallAsync(string packagePath, string packageHash, IReadOnlyList<string> grants, bool confirmed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grants);
        (PluginPackage package, string hash) = Read(packagePath);
        if (hash != packageHash)
        {
            throw new InvalidOperationException("The package changed since it was shown: look at it again.");
        }

        SignatureCheck signature = PluginSignature.Check(package);
        if (signature.State == SignatureState.Invalid)
        {
            throw new InvalidOperationException($"The author signature doesn't verify: {signature.Problem}");
        }

        if (!confirmed && (signature.State == SignatureState.None || !_confinement.Level.Sandboxed))
        {
            throw new InvalidOperationException(!_confinement.Level.Sandboxed ? _confinement.Level.Description : "This plugin is unsigned: confirm to install it anyway.");
        }

        List<string> granted = [];
        foreach (string g in grants.Distinct(StringComparer.Ordinal))
        {
            granted.Add(PluginScope.TryParse(g, out PluginScope? scope) && package.Manifest.Permissions.Contains(scope)
                ? scope.ToString()
                : throw new InvalidOperationException($"{g} isn't a permission this plugin asks for."));
        }

        PluginManifest manifest = package.Manifest;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InstalledPlugin? before = _store.Find(manifest.Id);
            if (!confirmed && IsAnotherAuthor(before, signature))
            {
                throw new InvalidOperationException($"{manifest.Name} is installed from {before!.Author ?? "someone who didn't sign it"}, and this package isn't signed by the same author: confirm to replace it anyway.");
            }

            await StopAsync(manifest.Id).ConfigureAwait(false);
            _store.WriteCode(manifest.Id, manifest.Version.ToString(3), package.Files);
            if (before is not null && before.Version != manifest.Version.ToString(3))
            {
                PatientFile.DeleteDirectory(_store.CodeDirectory(manifest.Id, before.Version));
            }

            InstalledPlugin entry = new(manifest.Id, manifest.Version.ToString(3), true, granted, hash, signature.State, signature.Author);
            _store.Save(entry);
            _log.Write(manifest.Id, $"installed {entry.Version} ({hash}) with {string.Join(", ", granted)}");
            if (_active)
            {
                await StartAsync(entry, manifest).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, manifest.Id);
        return Status(manifest.Id)!;
    }

    /// <summary>Whether <paramref name="package"/> would replace <paramref name="installed"/> without showing that it's by the same author.</summary>
    internal static bool IsAnotherAuthor(InstalledPlugin? installed, SignatureCheck package)
    {
        return installed is not null && (installed.Signature == SignatureState.Verified || package.State == SignatureState.Verified)
            && (installed.Author is null || installed.Author != package.Author);
    }

    /// <summary>Every installed plugin and how it runs.</summary>
    public IReadOnlyList<PluginStatus> List() => [.. _store.List().Select(p => Status(p.Id)).OfType<PluginStatus>()];

    /// <summary>One plugin, or null.</summary>
    public PluginStatus? Status(string id)
    {
        if (_store.Find(id) is not { } installed || ManifestOf(installed) is not { } manifest)
        {
            return null;
        }

        string state = !installed.Enabled ? "disabled" : _running.TryGetValue(id, out RunningPlugin? r) ? r.State : "stopped";
        return new PluginStatus(installed, manifest, state, _running.TryGetValue(id, out RunningPlugin? running) ? running.LastError : installed.Disabled);
    }

    /// <summary>Turns a plugin on or off.</summary>
    public async Task<PluginStatus> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InstalledPlugin installed = _store.Find(id) ?? throw new InvalidOperationException($"{id} isn't installed.");
            _store.Save(installed with { Enabled = enabled, Disabled = null });
            await StopAsync(id).ConfigureAwait(false);
            if (enabled && _active && ManifestOf(installed) is { } manifest)
            {
                await StartAsync(_store.Find(id)!, manifest).ConfigureAwait(false);
            }

            _log.Write(id, enabled ? "enabled" : "disabled");
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, id);
        return Status(id)!;
    }

    /// <summary>Grants or revokes one permission (it must be one the plugin asks for); a running plugin restarts with it.</summary>
    public async Task<PluginStatus> SetGrantAsync(string id, string scope, bool granted, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InstalledPlugin installed = _store.Find(id) ?? throw new InvalidOperationException($"{id} isn't installed.");
            PluginManifest manifest = ManifestOf(installed) ?? throw new InvalidOperationException($"{id}'s files are damaged: install it again.");
            if (!PluginScope.TryParse(scope, out PluginScope? parsed) || !manifest.Permissions.Contains(parsed))
            {
                throw new InvalidOperationException($"{scope} isn't a permission {manifest.Name} asks for.");
            }

            List<string> now = [.. installed.Granted.Where(g => g != parsed.ToString())];
            if (granted)
            {
                now.Add(parsed.ToString());
            }

            _store.Save(installed with { Granted = now });
            _log.Write(id, $"{(granted ? "granted" : "revoked")} {parsed}");
            if (_running.ContainsKey(id))
            {
                await StopAsync(id).ConfigureAwait(false);
                await StartAsync(_store.Find(id)!, manifest).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, id);
        return Status(id)!;
    }

    /// <summary>Removes a plugin: stops it, deletes its code, and moves its data to the trash.</summary>
    public async Task RemoveAsync(string id, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopAsync(id).ConfigureAwait(false);
            _store.Remove(id);
            _store.RemoveFiles(id, _clock.GetUtcNow());
            _log.Write(id, "removed");
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, id);
    }

    /// <summary>The running plugins' UI contributions and commands.</summary>
    public (IReadOnlyList<LiveContribution> Contributions, IReadOnlyList<(string PluginId, PluginCommand Command)> Commands) Contributions()
    {
        List<LiveContribution> contributions = [];
        List<(string, PluginCommand)> commands = [];
        foreach (RunningPlugin plugin in _running.Values.Where(p => p.State == "running"))
        {
            PluginSession session = plugin.Session;
            if (session.HasAny(PluginScopeKind.UiContribute))
            {
                contributions.AddRange(session.Manifest.Contributions.Select(c => new LiveContribution(session.Manifest.Id, session.Manifest.Name, c, session.Contributions.GetValueOrDefault(c.Id, string.Empty))));
            }

            if (session.HasAny(PluginScopeKind.Commands))
            {
                commands.AddRange(session.Manifest.Commands.Select(c => (session.Manifest.Id, c)));
            }
        }

        return (contributions, commands);
    }

    /// <summary>Runs a plugin's command or UI action for the user.</summary>
    public Task<InvokeResult> InvokeAsync(string id, Invoke invoke, CancellationToken cancellationToken)
    {
        return _running.TryGetValue(id, out RunningPlugin? plugin)
            ? plugin.Session.InvokeAsync(invoke, _timings.InvokeTimeout, cancellationToken)
            : Task.FromResult(new InvokeResult { Ok = false, Message = $"{id} isn't running." });
    }

    /// <summary>Starts every enabled plugin (the daemon unlocked).</summary>
    public async Task StartAllAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _active = true;
            foreach (InstalledPlugin installed in _store.List().Where(p => p.Enabled))
            {
                if (ManifestOf(installed) is { } manifest)
                {
                    await StartAsync(installed, manifest).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops every plugin (the daemon locks or stops).</summary>
    public async Task StopAllAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _active = false;
            foreach (string id in _running.Keys.ToList())
            {
                await StopAsync(id).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAllAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    /// <summary>The .NET host plugins run on (the one this daemon runs on).</summary>
    internal static string Dotnet()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host))
        {
            return host;
        }

        DirectoryInfo? runtime = new(RuntimeEnvironment.GetRuntimeDirectory());
        string? root = runtime.Parent?.Parent?.Parent?.FullName;
        string dotnet = Path.Combine(root ?? "/usr/share/dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return File.Exists(dotnet) ? dotnet : "dotnet";
    }

    private static (PluginPackage Package, string Hash) Read(string packagePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(packagePath);
        FileInfo file = new(packagePath);
        if (!file.Exists || file.Length > PluginPackage.MaxBytes)
        {
            throw new InvalidOperationException(file.Exists ? "The package is larger than 50 MiB." : "No such package file.");
        }

        byte[] bytes = File.ReadAllBytes(packagePath);
        using MemoryStream stream = new(bytes, writable: false);
        return PluginPackage.TryRead(stream, out PluginPackage? package, out IReadOnlyList<string> errors)
            ? (package, Hashing.Blake3(bytes).ToString())
            : throw new InvalidOperationException($"The package is refused: {string.Join("; ", errors)}");
    }

    private PluginManifest? ManifestOf(InstalledPlugin installed)
    {
        string toml = Path.Combine(_store.CodeDirectory(installed.Id, installed.Version), "plugin.toml");
        return File.Exists(toml) && PluginManifest.TryParse(File.ReadAllText(toml), out PluginManifest? manifest, out _) ? manifest : null;
    }

    private async Task StartAsync(InstalledPlugin installed, PluginManifest manifest)
    {
        List<PluginScope> grants = [.. installed.Granted.Select(g => PluginScope.TryParse(g, out PluginScope? s) ? s : null).OfType<PluginScope>()];
        RunningPlugin plugin = new(this, installed, manifest, grants);
        _running[manifest.Id] = plugin;
        await plugin.LaunchAsync().ConfigureAwait(false);
    }

    private async Task StopAsync(string id)
    {
        if (_running.TryRemove(id, out RunningPlugin? plugin))
        {
            await plugin.StopAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A plugin that crashed too often is turned off, with a notification.</summary>
    private void TurnOff(RunningPlugin plugin, string reason)
    {
        _running.TryRemove(plugin.Session.Manifest.Id, out _);
        if (_store.Find(plugin.Session.Manifest.Id) is { } installed)
        {
            _store.Save(installed with { Enabled = false, Disabled = reason });
        }

        _log.Write(plugin.Session.Manifest.Id, $"turned off: {reason}");
        _backend.Notify(plugin.Session.Manifest.Id, $"{plugin.Session.Manifest.Name} was turned off", reason);
        Changed?.Invoke(this, plugin.Session.Manifest.Id);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin {Id} exited unexpectedly ({Code}); restart {Count}.")]
    private static partial void LogCrashed(ILogger logger, string id, int code, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Plugin {Id} couldn't start.")]
    private static partial void LogStartFailed(ILogger logger, string id, Exception exception);

    /// <summary>One plugin while it's enabled and the daemon runs: its server, its process, and their supervision.</summary>
    private sealed class RunningPlugin : IAsyncDisposable
    {
        private const int LongestLine = 500;
        private readonly PluginManager _host;
        private readonly Queue<DateTimeOffset> _crashes = new();
        private readonly CancellationTokenSource _stop = new();
        private WebApplication? _server;
        private PluginProcess? _process;
        private bool _stopping;
        private bool _stopped;
        private volatile bool _silenced;
        private string _state = "starting";

        public RunningPlugin(PluginManager host, InstalledPlugin installed, PluginManifest manifest, IReadOnlyList<PluginScope> grants)
        {
            _host = host;
            Installed = installed;
            Session = NewSession(manifest, grants, Path.Combine(host._staging, manifest.Id));

            // Uploads it never attached: nobody knows their handles any more.
            PatientFile.DeleteDirectory(Session.StagingDirectory);
            Directory.CreateDirectory(Session.StagingDirectory);
            Socket = Path.Combine(host._socketDirectory, $"p-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.Id)))[..12]}.sock");
        }

        public InstalledPlugin Installed { get; }

        public PluginSession Session { get; private set; }

        public string Socket { get; }

        /// <summary>starting (until it connected), running, restarting or stopped.</summary>
        public string State => _state == "running" && !Session.HasChannel ? "starting" : _state;

        public string? LastError { get; private set; }

        public async Task LaunchAsync()
        {
            try
            {
                await StartServerAsync().ConfigureAwait(false);
                StartProcess();
                _ = Task.Run(() => HealthAsync(_stop.Token), CancellationToken.None);
            }
            catch (Exception e)
            {
                LogStartFailed(_host._logger, Session.Manifest.Id, e);
                LastError = e.Message;
                _state = "stopped";
            }
        }

        public ValueTask DisposeAsync() => new(StopAsync());

        public async Task StopAsync()
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _stopping = true;
            await _stop.CancelAsync().ConfigureAwait(false);
            if (_process is { Process: { HasExited: false } process })
            {
                Session.Send(new HostMessage { Shutdown = new Shutdown() });
                using CancellationTokenSource grace = new(TimeSpan.FromSeconds(3));
                try
                {
                    await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }

            _process?.Dispose();
            if (_server is not null)
            {
                await PluginServer.StopAsync(_server).ConfigureAwait(false);
            }

            PatientFile.Delete(Socket);
            _state = "stopped";
            _stop.Dispose();
        }

        private async Task StartServerAsync()
        {
            Directory.CreateDirectory(_host._socketDirectory);
            _server = await PluginServer.StartAsync(Session, Socket, _host._confinement.Identity(Launch()), _stop.Token).ConfigureAwait(false);
        }

        private void StartProcess()
        {
            PluginProcess started = _host._confinement.Start(Launch());
            _process = started;
            _state = "running";
            Session.LastPong = _host._clock.GetUtcNow();
            _ = Task.Run(() => ReadAsync(started.Output), CancellationToken.None);
            _ = Task.Run(() => ReadAsync(started.Error), CancellationToken.None);

            // Raised at once if it ended already.
            started.Process.Exited += (_, _) => _ = Task.Run(OnExitedAsync, CancellationToken.None);
            started.Process.EnableRaisingEvents = true;

            // The token goes on stdin (SPEC §11.5's way for the sidecar): never in an argument or the environment.
            started.Input.WriteLine(Session.Token);
            started.Input.Close();
        }

        private PluginLaunch Launch()
        {
            return new PluginLaunch(Dotnet(), _host._store.CodeDirectory(Installed.Id, Installed.Version), Session.Manifest.Entry, _host._store.DataDirectory(Installed.Id), Socket);
        }

        private async Task ReadAsync(TextReader output)
        {
            try
            {
                // Not line by line: a plugin that never ends its line would fill the memory with it.
                char[] buffer = new char[4096];
                StringBuilder line = new();
                int read;
                while ((read = await output.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    foreach (char c in buffer.AsSpan(0, read))
                    {
                        if (c == '\n')
                        {
                            Output(line.ToString());
                            line.Clear();
                        }
                        else if (line.Length < LongestLine && c != '\r')
                        {
                            line.Append(c);
                        }
                    }
                }

                Output(line.ToString());
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // It ended.
            }
        }

        private void Output(string line)
        {
            if (line.Length == 0)
            {
                return;
            }

            if (Session.Limits.TryLine())
            {
                _silenced = false;
                _host._log.Write(Session.Manifest.Id, $"says: {line}");
            }
            else if (!_silenced)
            {
                _silenced = true;
                _host._log.Write(Session.Manifest.Id, "says more than is logged");
            }
        }

        private async Task HealthAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(_host._timings.HealthInterval, _host._clock, cancellationToken).ConfigureAwait(false);
                    if (!Session.HasChannel)
                    {
                        continue;
                    }

                    Session.Send(new HostMessage { Ping = new Ping { Nonce = Guid.NewGuid().ToString("N") } });
                    if (_host._clock.GetUtcNow() - Session.LastPong > _host._timings.HealthTimeout && _process is { Process: { HasExited: false } stuck })
                    {
                        LastError = "It stopped answering.";
                        stuck.Kill(entireProcessTree: true);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        }

        private async Task OnExitedAsync()
        {
            if (_stopping)
            {
                return;
            }

            int code = _process?.Process.ExitCode ?? -1;
            DateTimeOffset now = _host._clock.GetUtcNow();
            _crashes.Enqueue(now);
            while (_crashes.Count > 0 && now - _crashes.Peek() > _host._timings.CrashWindow)
            {
                _crashes.Dequeue();
            }

            LastError ??= $"It exited with code {code}.";
            if (_crashes.Count >= _host._timings.MaxCrashes)
            {
                await StopAsync().ConfigureAwait(false);
                _host.TurnOff(this, $"It crashed {_crashes.Count} times in {_host._timings.CrashWindow.TotalMinutes:0} minutes. Turn it on again in Settings → Plugins.");
                return;
            }

            LogCrashed(_host._logger, Session.Manifest.Id, code, _crashes.Count);
            _state = "restarting";
            _host.Changed?.Invoke(_host, Session.Manifest.Id);
            TimeSpan pause = _host._timings.Backoff[Math.Min(_crashes.Count, _host._timings.Backoff.Count) - 1];
            try
            {
                await Task.Delay(pause, _host._clock, _stop.Token).ConfigureAwait(false);
                if (!_stopping)
                {
                    _process?.Dispose();
                    Session = NewSession(Session.Manifest, Session.Granted, Session.StagingDirectory);
                    await StopServerAsync().ConfigureAwait(false);
                    await StartServerAsync().ConfigureAwait(false);
                    StartProcess();
                    LastError = null;
                    _host.Changed?.Invoke(_host, Session.Manifest.Id);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                // Stopped meanwhile.
            }
            catch (Exception e)
            {
                LastError = e.Message;
                _state = "stopped";
            }
        }

        private PluginSession NewSession(PluginManifest manifest, IReadOnlyList<PluginScope> grants, string staging)
        {
            PluginSession session = new(manifest, grants, _host._backend, staging, _host._log, _host._clock, _host._limits.GetOrAdd(manifest.Id, _ => new PluginLimits(_host._clock)));
            session.ContributionChanged += (_, _) => _host.Changed?.Invoke(_host, manifest.Id);
            session.Connected += (_, _) => _host.Changed?.Invoke(_host, manifest.Id);
            return session;
        }

        private async Task StopServerAsync()
        {
            if (_server is { } server)
            {
                _server = null;
                await PluginServer.StopAsync(server).ConfigureAwait(false);
            }
        }
    }
}
