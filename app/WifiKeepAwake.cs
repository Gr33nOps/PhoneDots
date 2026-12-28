namespace PhoneDots;

/// <summary>
/// Android naps its Wi-Fi radio between packets, which delays adb's replies by 100 ms or more and makes
/// the audio stutter. A tiny ping every 50 ms keeps the radio awake (measured: 162 ms -> 4 ms typical reply).
/// With keep-awake off it pings once a second, only to measure the connection.
/// </summary>
public sealed class WifiKeepAwake : IDisposable
{
    private const int TimeoutMs = 800;
    private readonly string _host;
    private readonly Queue<long> _replies = new();
    private readonly CancellationTokenSource _stop = new();

    public bool KeepsAwake { get; }

    public WifiKeepAwake(string host, bool keepAwake)
    {
        _host = host;
        KeepsAwake = keepAwake;
        _ = Task.Run(RunAsync);
    }

    /// <summary>Typical reply time over the last few seconds, or null until there are enough replies.</summary>
    public long? TypicalReplyMs
    {
        get
        {
            lock (_replies)
                return _replies.Count < 3 ? null : _replies.Order().ElementAt(_replies.Count / 2);
        }
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(KeepsAwake ? 50 : 1000));
        var pinger = new Stack<Pinger>();   // several can be on their way while the phone naps
        var all = new List<Pinger>();
        try
        {
            do
            {
                Pinger? free;
                lock (pinger) pinger.TryPop(out free);
                if (free == null)
                {
                    if (all.Count >= 16) continue;
                    try { all.Add(free = new Pinger(_host)); }
                    catch { continue; } // no network just now
                }
                _ = SendAsync(free, pinger);
            }
            while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) { }
        finally { foreach (var one in all) one.Dispose(); }
    }

    private async Task SendAsync(Pinger pinger, Stack<Pinger> free)
    {
        try
        {
            long reply = await pinger.SendAsync(TimeoutMs) ?? TimeoutMs;
            lock (_replies)
            {
                _replies.Enqueue(reply);
                while (_replies.Count > (KeepsAwake ? 100 : 5)) _replies.Dequeue();
            }
        }
        catch { } // a lost phone is handled by the stream itself
        lock (free) free.Push(pinger);
    }

    public void Dispose() => _stop.Cancel();
}
