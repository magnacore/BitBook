// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Sdk;
using Grpc.Core;

namespace BitBook.Plugins.Tests;

/// <summary>
/// The SDK's upload tells why the host refused (TODO 5.38). gRPC reports a refusal during a write as <c>Cancelled</c>, about
/// once in thousands of calls on a busy computer, so these tests play the host.
/// </summary>
public sealed class UploadTests
{
    private static readonly RpcException Refused = new(new Status(StatusCode.ResourceExhausted, "reached its limit of media a day"));

    [Fact]
    public async Task ARefusalWhileItWritesSaysWhy()
    {
        TaskCompletionSource<MediaHandle> answer = new();
        Writer writer = new((_, _) =>
        {
            answer.TrySetException(Refused);
            return Task.FromException(new RpcException(new Status(StatusCode.Cancelled, string.Empty)));
        });

        RpcException e = await Assert.ThrowsAsync<RpcException>(() => UploadAsync(writer, answer.Task, 10));

        Assert.Equal((StatusCode.ResourceExhausted, "reached its limit of media a day"), (e.StatusCode, e.Status.Detail));
    }

    [Fact]
    public async Task ARefusalEndsAWriteThatWaitsForRoom()
    {
        TaskCompletionSource<MediaHandle> answer = new();
        int writes = 0;
        Writer writer = new((_, _) =>
        {
            if (++writes < 2)
            {
                return Task.CompletedTask;
            }

            answer.TrySetException(Refused);
            return Task.Delay(Timeout.Infinite, CancellationToken.None);
        });

        RpcException e = await Assert.ThrowsAsync<RpcException>(() => UploadAsync(writer, answer.Task, 5_000_000).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        Assert.Equal((StatusCode.ResourceExhausted, 2, false), (e.StatusCode, writes, writer.Completed));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(1024 * 1024, 1)]
    [InlineData((2 * 1024 * 1024) + 5, 3)]
    public async Task TheWholeFileGoesWithItsNameFirst(int size, int messages)
    {
        TaskCompletionSource<MediaHandle> answer = new();
        List<MediaChunk> sent = [];
        Writer writer = new((chunk, _) =>
        {
            sent.Add(chunk);
            return Task.CompletedTask;
        })
        { WhenCompleted = () => answer.SetResult(new MediaHandle { Handle = "h1" }) };

        Assert.Equal("h1", await UploadAsync(writer, answer.Task, size));

        Assert.Equal(["lake.jpg", .. Enumerable.Repeat(string.Empty, messages - 1)], sent.Select(c => c.Name));
        Assert.Equal(Content(size), sent.SelectMany(c => c.Data.ToByteArray()));
    }

    private static byte[] Content(int size) => [.. Enumerable.Range(0, size).Select(i => (byte)(i % 251))];

    private static async Task<string> UploadAsync(Writer writer, Task<MediaHandle> answer, int size)
    {
        using MemoryStream content = new(Content(size));
        return await new Publishing.PublishingClient(new Host(writer, answer)).UploadAsync("lake.jpg", content, TestContext.Current.CancellationToken);
    }

    /// <summary>What the plugin writes to.</summary>
    private sealed class Writer(Func<MediaChunk, CancellationToken, Task> write) : IClientStreamWriter<MediaChunk>
    {
        public Action? WhenCompleted { get; init; }

        public bool Completed { get; private set; }

        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(MediaChunk message) => write(message, CancellationToken.None);

        public Task WriteAsync(MediaChunk message, CancellationToken cancellationToken) => write(message, cancellationToken);

        public Task CompleteAsync()
        {
            Completed = true;
            WhenCompleted?.Invoke();
            return Task.CompletedTask;
        }
    }

    /// <summary>A host that answers an upload as the test says.</summary>
    private sealed class Host(IClientStreamWriter<MediaChunk> writer, Task<MediaHandle> answer) : CallInvoker
    {
        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) =>
            (AsyncClientStreamingCall<TRequest, TResponse>)(object)new AsyncClientStreamingCall<MediaChunk, MediaHandle>(writer, answer, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();
    }
}
