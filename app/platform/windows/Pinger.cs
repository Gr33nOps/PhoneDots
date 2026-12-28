using System.Net.NetworkInformation;

namespace PhoneDots;

/// <summary>Measures how fast a phone answers.</summary>
internal sealed class Pinger : IDisposable
{
    private static readonly byte[] Payload = new byte[8];
    private readonly string _host;
    private readonly Ping _ping = new();

    public Pinger(string host) => _host = host;

    /// <summary>The time until the answer, or null if there was none.</summary>
    public async Task<long?> SendAsync(int timeoutMs)
    {
        var reply = await _ping.SendPingAsync(_host, timeoutMs, Payload);
        return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
    }

    public void Dispose() => _ping.Dispose();
}
