using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CapsWriter.Platform.Net;

/// <summary>Sends each output text as one UTF-8 datagram to the configured targets (old udp_broadcaster).</summary>
public static class UdpBroadcaster
{
    public static void Send(string text, IEnumerable<string> targets, Action<string>? log = null)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        foreach (var target in targets)
        {
            if (!TryParseEndpoint(target, out var endpoint))
            {
                log?.Invoke($"Invalid UDP target \"{target}\"");
                continue;
            }
            try
            {
                using var client = new UdpClient { EnableBroadcast = true };
                client.Send(bytes, bytes.Length, endpoint);
            }
            catch (SocketException ex)
            {
                log?.Invoke($"UDP send to {target} failed: {ex.Message}");
            }
        }
    }

    public static bool TryParseEndpoint(string text, out IPEndPoint endpoint)
    {
        endpoint = null!;
        int colon = text.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(text[(colon + 1)..], out var port) || port is <= 0 or > 65535)
            return false;
        var host = text[..colon].Trim('[', ']', ' ');
        if (IPAddress.TryParse(host, out var ip))
        {
            endpoint = new IPEndPoint(ip, port);
            return true;
        }
        try
        {
            var address = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (address is null)
                return false;
            endpoint = new IPEndPoint(address, port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}

/// <summary>Listens for "START" / "STOP" datagrams that start and finish a dictation (old udp_control).</summary>
public sealed class UdpController : IDisposable
{
    private readonly IUdpControlReceiver _receiver;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _receiveLoop;
    private int _disposed;
    internal Task Completion => _receiveLoop;

    public UdpController(IPEndPoint endpoint, Action start, Action stop, Action<string>? log = null)
        : this(new SocketControlReceiver(endpoint), start, stop, log) { }

    internal UdpController(IUdpControlReceiver receiver, Action start, Action stop, Action<string>? log = null)
    {
        _receiver = receiver;
        log?.Invoke($"UDP control listening on {receiver.Endpoint}");
        _receiveLoop = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await _receiver.ReceiveAsync(_cts.Token).ConfigureAwait(false);
                    if (_cts.IsCancellationRequested) break;
                    var command = Encoding.UTF8.GetString(result.Buffer).Trim().ToUpperInvariant();
                    if (command == "START")
                        start();
                    else if (command == "STOP")
                        stop();
                    else
                        log?.Invoke($"Unknown UDP command \"{command}\" from {result.RemoteEndPoint}");
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    if (!_cts.IsCancellationRequested)
                        log?.Invoke($"UDP control error: {ex.Message}");
                    break;
                }
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _receiver.Dispose();
        // The receive loop still reads its cancellation source until it has observed shutdown.
        _ = _receiveLoop.ContinueWith(_ => _cts.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

internal interface IUdpControlReceiver : IDisposable
{
    string Endpoint { get; }
    ValueTask<UdpReceiveResult> ReceiveAsync(CancellationToken cancellation);
}

internal sealed class SocketControlReceiver : IUdpControlReceiver
{
    private readonly UdpClient _client = new();
    public string Endpoint { get; }
    public SocketControlReceiver(IPEndPoint endpoint)
    {
        Endpoint = endpoint.ToString();
        try
        {
            _client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _client.Client.Bind(endpoint);
        }
        catch { _client.Dispose(); throw; }
    }
    public ValueTask<UdpReceiveResult> ReceiveAsync(CancellationToken cancellation) => _client.ReceiveAsync(cancellation);
    public void Dispose() => _client.Dispose();
}
