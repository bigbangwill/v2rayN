using System.Diagnostics;
using System.Net.Http;

namespace v2rayN.Desktop.Common;

internal sealed class TunnelDownloadMonitor : IDisposable
{
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
    }) { Timeout = TimeSpan.FromMilliseconds(750) };
    private Dictionary<string, ulong> _previous = new(StringComparer.Ordinal);
    private Dictionary<string, ulong> _current = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ulong> _downloads = new(StringComparer.OrdinalIgnoreCase);
    private long _lastSample;

    public async Task<DownloadRow[]> SampleAsync(CancellationToken cancellationToken)
    {
        var snapshot = await ClashApiManager.Instance.GetConnections(_client, cancellationToken).ConfigureAwait(false);
        return CalculateRates(snapshot?.connections, Stopwatch.GetTimestamp());
    }

    internal DownloadRow[] CalculateRates(List<ConnectionItem>? connections, long now)
    {
        _current.Clear();
        _downloads.Clear();
        foreach (var connection in connections ?? [])
        {
            if (connection.id is not { Length: > 0 } id
                || connection.metadata?.type is not { } inbound
                || (inbound != "tun" && !inbound.StartsWith("tun/", StringComparison.Ordinal))
                || connection.metadata.processPath is not { Length: > 0 } path
                || !Path.IsPathFullyQualified(path))
            {
                continue;
            }

            _current[id] = connection.download;
            if (_previous.TryGetValue(id, out var previous) && connection.download > previous)
            {
                _downloads[path] = _downloads.GetValueOrDefault(path) + connection.download - previous;
            }
        }

        var elapsed = Stopwatch.GetElapsedTime(_lastSample, now).TotalSeconds;
        (_previous, _current) = (_current, _previous);
        _lastSample = now;
        return _downloads.Count == 0 || elapsed <= 0
            ? []
            : _downloads
                .OrderByDescending(item => item.Value)
                .ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Select(item => new DownloadRow(Path.GetFileNameWithoutExtension(item.Key), null, item.Value / elapsed))
                .ToArray();
    }

    public void Reset()
    {
        _previous.Clear();
        _current.Clear();
        _downloads.Clear();
        _lastSample = 0;
    }

    public void Dispose() => _client.Dispose();
}
