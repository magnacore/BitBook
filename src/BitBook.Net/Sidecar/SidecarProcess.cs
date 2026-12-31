// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using BitBook.Contracts;
using BitBook.Contracts.Sidecar.V1;
using Google.Protobuf;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using SidecarApi = BitBook.Contracts.Sidecar.V1.Sidecar;

namespace BitBook.Net.Sidecar;

/// <summary>Where the sidecar binary is and what it gets at launch (<c>sidecar.proto</c> LAUNCH, ADR-0014).</summary>
/// <param name="BinaryPath">The <c>bitbook-net</c> executable.</param>
/// <param name="RuntimeDirectory">A per-user directory for the socket. It's created with mode 0700 if missing.</param>
/// <param name="StoreDirectory">The blob store (<c>.local/blobs/</c>).</param>
/// <param name="StagingDirectory">Where hash sequences are reassembled (<c>.local/staging/</c>).</param>
/// <param name="FolderRoot">The BitBook folder.</param>
public sealed record SidecarLaunchOptions(string BinaryPath, string RuntimeDirectory, string StoreDirectory, string StagingDirectory, string FolderRoot);

/// <summary>Starts sidecar processes. A strategy, so the supervisor can be tested with failing launchers.</summary>
public interface ISidecarLauncher
{
    /// <summary>Starts one sidecar and connects to it.</summary>
    /// <exception cref="NetworkException">It couldn't be started.</exception>
    public Task<ISidecarInstance> LaunchAsync(CancellationToken cancellationToken);
}

/// <summary>One running sidecar.</summary>
public interface ISidecarInstance : IAsyncDisposable
{
    /// <summary>The generated gRPC client, authenticated with this launch's token.</summary>
    public SidecarApi.SidecarClient Client { get; }

    /// <summary>Completes when the process exits.</summary>
    public Task Exited { get; }

    /// <summary>Kills the process at once (a hung sidecar, or crash tests).</summary>
    public void Kill();
}

/// <summary>Launches the real <c>bitbook-net</c> binary.</summary>
/// <param name="options">Paths.</param>
/// <param name="endpointSecretKey">The device's endpoint key (32 bytes). It's copied; the caller keeps ownership.</param>
public sealed class ProcessSidecarLauncher(SidecarLaunchOptions options, ReadOnlyMemory<byte> endpointSecretKey) : ISidecarLauncher, IDisposable
{
    /// <summary>The largest gRPC message, as on the sidecar side (5 MiB).</summary>
    public const int MaxMessageBytes = 5 * 1024 * 1024;

    /// <summary>The longest Unix socket path every supported OS accepts (macOS allows 104 bytes).</summary>
    public const int MaxSocketPathBytes = 103;

    /// <summary>The metadata key of the session token.</summary>
    public const string TokenMetadata = "x-bitbook-sidecar-token";

    /// <summary>
    /// How long a started sidecar may take to accept connections: long, because one killed for being slow is only started
    /// again, as slowly (a virus scanner reads the whole program first, TODO 5.31). One that ends is noticed at once.
    /// </summary>
    private static readonly TimeSpan SocketTimeout = TimeSpan.FromSeconds(30);
    private bool _disposed;
    private readonly byte[] _key = endpointSecretKey.Length == 32 ? endpointSecretKey.ToArray() : throw new ArgumentException("The endpoint key is 32 bytes.", nameof(endpointSecretKey));

    /// <inheritdoc />
    public async Task<ISidecarInstance> LaunchAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        PrivateDirectory.Ensure(options.RuntimeDirectory);
        string socket = Path.Combine(Path.GetFullPath(options.RuntimeDirectory), $"net-{RandomNumberGenerator.GetHexString(8, lowercase: true)}.sock");
        if (!OperatingSystem.IsWindows() && System.Text.Encoding.UTF8.GetByteCount(socket) > MaxSocketPathBytes)
        {
            throw new NetworkException(NetworkErrorKind.NotRunning, $"the socket path is longer than {MaxSocketPathBytes} bytes (a Unix limit): use a shorter runtime directory");
        }
        byte[] token = RandomNumberGenerator.GetBytes(32);

        ProcessStartInfo start = new(options.BinaryPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("serve");
        if (OperatingSystem.IsWindows())
        {
            // Windows: the named pipe that stands for this socket path (SPEC §11.5, TODO 2.2b).
            start.ArgumentList.Add("--pipe");
            start.ArgumentList.Add(@"\\.\pipe\" + LocalSocket.PipeName(socket));
        }
        else
        {
            start.ArgumentList.Add("--socket");
            start.ArgumentList.Add(socket);
        }
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new NetworkException(NetworkErrorKind.NotRunning, "the sidecar didn't start");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new NetworkException(NetworkErrorKind.NotRunning, $"the sidecar binary can't be started: {e.Message}", e);
        }

        // Drain its output so a chatty sidecar never blocks on a full pipe.
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        SidecarProcessInstance instance = new(process, socket, token);
        try
        {
            await WriteBootstrapAsync(process.StandardInput.BaseStream, token, cancellationToken).ConfigureAwait(false);
            await WaitForSocketAsync(process, socket, cancellationToken).ConfigureAwait(false);
            instance.Connect();
            return instance;
        }
        catch
        {
            await instance.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Zeroes the copied key.</summary>
    public void Dispose()
    {
        _disposed = true;
        CryptographicOperations.ZeroMemory(_key);
    }

    private async Task WriteBootstrapAsync(Stream stdin, byte[] token, CancellationToken cancellationToken)
    {
        Bootstrap bootstrap = new()
        {
            SessionToken = ByteString.CopyFrom(token),
            EndpointSecretKey = ByteString.CopyFrom(_key),
            StoreDir = Path.GetFullPath(options.StoreDirectory),
            StagingDir = Path.GetFullPath(options.StagingDirectory),
            FolderRoot = Path.GetFullPath(options.FolderRoot),
        };
        byte[] body = bootstrap.ToByteArray();
        byte[] framed = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(framed, (uint)body.Length);
        body.CopyTo(framed, 4);
        try
        {
            // stdin stays open afterwards: when this process dies, the sidecar sees end of file and exits.
            await stdin.WriteAsync(framed, cancellationToken).ConfigureAwait(false);
            await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(body);
            CryptographicOperations.ZeroMemory(framed);
        }
    }

    private static async Task WaitForSocketAsync(Process process, string socket, CancellationToken cancellationToken)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (!await LocalSocket.IsListeningAsync(socket, cancellationToken).ConfigureAwait(false))
        {
            if (process.HasExited)
            {
                throw new NetworkException(NetworkErrorKind.NotRunning, $"the sidecar exited at start with code {process.ExitCode}");
            }

            if (waited.Elapsed > SocketTimeout)
            {
                throw new NetworkException(NetworkErrorKind.Timeout, "the sidecar didn't open its socket");
            }

            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>One launched process and its authenticated channel.</summary>
    private sealed class SidecarProcessInstance(Process process, string socket, byte[] token) : ISidecarInstance
    {
        private GrpcChannel? _channel;
        private SidecarApi.SidecarClient? _client;

        public SidecarApi.SidecarClient Client => _client ?? throw new InvalidOperationException("Not connected.");

        public Task Exited { get; } = process.WaitForExitAsync();

        public void Connect()
        {
            SocketsHttpHandler handler = new()
            {
                ConnectCallback = (_, cancellationToken) => LocalSocket.ConnectAsync(socket, cancellationToken),
            };
            _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = handler,
                MaxReceiveMessageSize = MaxMessageBytes,
                MaxSendMessageSize = MaxMessageBytes,
            });
            string hex = Convert.ToHexStringLower(token);
            CryptographicOperations.ZeroMemory(token);
            _client = new SidecarApi.SidecarClient(_channel.Intercept(metadata =>
            {
                metadata.Add(TokenMetadata, hex);
                return metadata;
            }));
        }

        public void Kill()
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited)
            {
                // Closing stdin is the polite shutdown (the sidecar exits on end of file); kill if it lingers.
                try
                {
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // The pipe is already broken.
                }

                Task finished = await Task.WhenAny(Exited, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                if (finished != Exited)
                {
                    Kill();
                }
            }

            _channel?.Dispose();
            process.Dispose();
        }
    }
}

/// <summary>Creates a directory private to the user (mode 0700 on Unix, SPEC §11.5).</summary>
internal static class PrivateDirectory
{
    public static void Ensure(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        UnixFileMode mode = File.GetUnixFileMode(path);
        if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
        {
            throw new NetworkException(NetworkErrorKind.NotRunning, $"{path} must be private to this user (mode 0700)");
        }
    }
}
