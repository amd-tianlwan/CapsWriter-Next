using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using CapsWriter.Platform.Net;

namespace CapsWriter.Tests;

public sealed class UdpControllerTests
{
    private sealed class Receiver : IUdpControlReceiver
    {
        private readonly Channel<UdpReceiveResult> _packets = Channel.CreateUnbounded<UdpReceiveResult>();
        public string Endpoint => "test-receiver";
        public int Disposals;
        public CancellationToken ObservedCancellation;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<CancellationToken, ValueTask<UdpReceiveResult>>? Receive;
        public ValueTask<UdpReceiveResult> ReceiveAsync(CancellationToken cancellation)
        {
            ObservedCancellation = cancellation;
            Entered.TrySetResult();
            return Receive is null ? _packets.Reader.ReadAsync(cancellation) : Receive(cancellation);
        }
        public void Send(string command) => _packets.Writer.TryWrite(Packet(command));
        public void Dispose() => Disposals++;
    }

    private static UdpReceiveResult Packet(string text) => new(Encoding.UTF8.GetBytes(text), new(IPAddress.Loopback, 12345));

    [Fact]
    public async Task StartStopCommandsKeepWhitespaceCaseAndOrderingSemantics()
    {
        var receiver = new Receiver();
        var calls = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var controller = new UdpController(receiver, () => calls.Add("start"), () => { calls.Add("stop"); done.TrySetResult(); });
        receiver.Send(" \tstart\r\n");
        receiver.Send("StOp");
        await done.Task.WaitAsync(TimeSpan.FromSeconds(2));
        controller.Dispose();
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["start", "stop"], calls);
        Assert.Equal(1, receiver.Disposals);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown 中文")]
    public async Task UnknownCommandsAreLoggedAndDoNotPreventTheNextValidCommand(string command)
    {
        var receiver = new Receiver();
        var logs = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        using var controller = new UdpController(receiver, () => { starts++; done.TrySetResult(); }, () => throw new InvalidOperationException("unexpected STOP"), logs.Add);
        receiver.Send(command);
        receiver.Send("START");
        await done.Task.WaitAsync(TimeSpan.FromSeconds(2));
        controller.Dispose();
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, starts);
        Assert.Contains(logs, line => line == $"Unknown UDP command \"{command.ToUpperInvariant()}\" from 127.0.0.1:12345");
    }

    [Fact]
    public async Task DisposeCancelsThePendingReceiveAndClosesExactlyOnce()
    {
        var receiver = new Receiver();
        var logs = new List<string>();
        var controller = new UdpController(receiver, () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), logs.Add);
        await receiver.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        controller.Dispose();
        controller.Dispose();
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(receiver.ObservedCancellation.IsCancellationRequested);
        Assert.Equal(1, receiver.Disposals);
        Assert.DoesNotContain(logs, line => line.StartsWith("UDP control error"));
    }

    [Fact]
    public async Task AReceiveCompletingAfterDisposeCannotStartADictation()
    {
        var reply = new TaskCompletionSource<UdpReceiveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new Receiver { Receive = _ => new(reply.Task) };
        int starts = 0;
        using var controller = new UdpController(receiver, () => starts++, () => { });
        await receiver.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        controller.Dispose();
        reply.TrySetResult(Packet("START"));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, starts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SocketOrReceiverFailureIsLoggedAndStopsTheLoop(bool disposed)
    {
        var receiver = new Receiver
        {
            Receive = _ => ValueTask.FromException<UdpReceiveResult>(disposed ? new ObjectDisposedException("receiver") : new SocketException((int)SocketError.ConnectionReset)),
        };
        var logs = new List<string>();
        using var controller = new UdpController(receiver, () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), logs.Add);
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(logs, line => line.StartsWith("UDP control error:"));
        controller.Dispose();
        Assert.Equal(1, receiver.Disposals);
    }

    [Fact]
    public async Task DisposeBeforeTheReceiveLoopRunsStillFinishesCleanly()
    {
        var receiver = new Receiver();
        var controller = new UdpController(receiver, () => throw new InvalidOperationException(), () => throw new InvalidOperationException());
        controller.Dispose();
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, receiver.Disposals);
    }
}
