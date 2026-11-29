using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace v2rayN.Desktop.Common;

[SupportedOSPlatform("windows")]
internal sealed partial class ProxyDownloadMonitor
{
    private const int LegacyRecordSize = 52;
    private const int RecordSize = 56;
    private const uint TcpProtocol = 6;
    private const uint UdpProtocol = 17;
    private const uint OwnerPidUdpEndpoints = 1;
    private const int MaxConnections = 4096;
    private const uint InsufficientBuffer = 122;
    private const uint OwnerPidConnections = 4;
    private const int IPv4 = 2;
    private const int IPv6 = 23;
    private readonly byte[] _header = new byte[8];
    private static readonly UInt128 MappedIPv4Wildcard = 0xffff00000000UL;
    private readonly Dictionary<SocketPair, int> _tcpOwners = new();
    private readonly Dictionary<SocketEndpoint, int> _udpOwners = new();
    private readonly Dictionary<int, ulong> _received = new();
    private Dictionary<ulong, ulong> _previous = new();
    private Dictionary<ulong, ulong> _current = new();
    private string? _pipeName;
    private long _lastSample;

    public async Task<DownloadRow[]> SampleAsync(
        string pipeName, int mainCorePid, int preCorePid, CancellationToken cancellationToken)
    {
        if (_pipeName != pipeName)
        {
            Reset();
            _pipeName = pipeName;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(750));
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
        await pipe.ReadExactlyAsync(_header, deadline.Token).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(4));
        var version = _header.AsSpan(0, 4);
        var recordSize = version.SequenceEqual("DL02"u8) ? RecordSize
            : version.SequenceEqual("DL01"u8) ? LegacyRecordSize : 0;
        if (recordSize == 0 || count is < 0 or > MaxConnections)
        {
            throw new IOException("Invalid Xray download monitor response.");
        }

        if (count == 0)
        {
            ResetCounters();
            return [];
        }

        var length = count * recordSize;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            await pipe.ReadExactlyAsync(buffer.AsMemory(0, length), deadline.Token).ConfigureAwait(false);
            return CalculateRates(buffer.AsSpan(0, length), recordSize, mainCorePid, preCorePid);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Reset()
    {
        _pipeName = null;
        ResetCounters();
    }

    private void ResetCounters()
    {
        _lastSample = 0;
        _previous.Clear();
        _current.Clear();
        _tcpOwners.Clear();
        _udpOwners.Clear();
        _received.Clear();
    }

    private DownloadRow[] CalculateRates(ReadOnlySpan<byte> records, int recordSize, int mainCorePid, int preCorePid)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_lastSample, now).TotalSeconds;
        _received.Clear();
        _current.Clear();
        _tcpOwners.Clear();
        _udpOwners.Clear();
        var needsIPv4Tcp = false;
        var needsIPv6Tcp = false;
        var needsUdp = false;

        for (var offset = 0; offset < records.Length; offset += recordSize)
        {
            var record = records.Slice(offset, recordSize);
            var id = BinaryPrimitives.ReadUInt64LittleEndian(record);
            if (id == 0)
            {
                continue;
            }

            var received = BinaryPrimitives.ReadUInt64LittleEndian(record[8..]);
            _current[id] = received;
            if (!_previous.TryGetValue(id, out var previous) || received <= previous)
            {
                continue;
            }

            switch (ReadProtocol(record))
            {
                case TcpProtocol:
                    var pair = ReadPair(record);
                    _tcpOwners.TryAdd(pair, 0);
                    if (IsMappedIPv4(pair.ClientAddress))
                    {
                        needsIPv4Tcp = true;
                    }
                    else
                    {
                        needsIPv6Tcp = true;
                    }
                    break;
                case UdpProtocol:
                    needsUdp = true;
                    break;
            }
        }

        if (needsIPv4Tcp)
        {
            MatchProcessIds(IPv4, udp: false);
        }
        if (needsIPv6Tcp)
        {
            MatchProcessIds(IPv6, udp: false);
        }
        if (needsUdp)
        {
            // A dual-stack UDP socket can serve IPv4 traffic while listed in the IPv6 table.
            MatchProcessIds(IPv4, udp: true);
            MatchProcessIds(IPv6, udp: true);
        }

        for (var offset = 0; offset < records.Length; offset += recordSize)
        {
            var record = records.Slice(offset, recordSize);
            var id = BinaryPrimitives.ReadUInt64LittleEndian(record);
            if (!_previous.TryGetValue(id, out var previous) || _current[id] <= previous)
            {
                continue;
            }

            var pid = ReadProtocol(record) switch
            {
                TcpProtocol => _tcpOwners.GetValueOrDefault(ReadPair(record)),
                UdpProtocol => GetUdpOwner(ReadClient(record)),
                _ => 0,
            };
            if (pid > 0 && pid != mainCorePid && pid != preCorePid)
            {
                _received[pid] = _received.GetValueOrDefault(pid) + (_current[id] - previous);
            }
        }

        (_previous, _current) = (_current, _previous);
        _lastSample = now;
        if (_received.Count == 0)
        {
            return [];
        }

        var rows = new List<DownloadRow>(_received.Count);
        foreach (var (pid, bytes) in _received.OrderByDescending(item => item.Value).ThenBy(item => item.Key))
        {
            if (GetProcessName(pid) is { } name)
            {
                rows.Add(new DownloadRow(name, pid, bytes / elapsed));
            }
        }
        return rows.ToArray();
    }

    private static SocketPair ReadPair(ReadOnlySpan<byte> record) => new(
        BinaryPrimitives.ReadUInt128BigEndian(record[16..]),
        BinaryPrimitives.ReadUInt128BigEndian(record[32..]),
        BinaryPrimitives.ReadUInt16BigEndian(record[48..]),
        BinaryPrimitives.ReadUInt16BigEndian(record[50..]));

    private static uint ReadProtocol(ReadOnlySpan<byte> record) => record.Length == LegacyRecordSize
        ? TcpProtocol
        : BinaryPrimitives.ReadUInt32LittleEndian(record[52..]);

    private static SocketEndpoint ReadClient(ReadOnlySpan<byte> record) => new(
        BinaryPrimitives.ReadUInt128BigEndian(record[16..]),
        BinaryPrimitives.ReadUInt16BigEndian(record[48..]));

    private static bool IsMappedIPv4(UInt128 address) => (address >> 32) == 0xffff;

    private int GetUdpOwner(SocketEndpoint client)
    {
        // An unbound UDP socket may be reported with a wildcard address.
        // An ambiguous binding is recorded with PID -1 and never attributed.
        if (_udpOwners.TryGetValue(client, out var pid))
        {
            return pid;
        }
        if (IsMappedIPv4(client.Address) &&
            _udpOwners.TryGetValue(client with { Address = MappedIPv4Wildcard }, out pid))
        {
            return pid;
        }
        return _udpOwners.GetValueOrDefault(client with { Address = 0 });
    }

    private static unsafe uint GetOwnerTable(byte* table, ref int size, int family, bool udp) => udp
        ? GetExtendedUdpTable(table, ref size, 0, family, OwnerPidUdpEndpoints, 0)
        : GetExtendedTcpTable(table, ref size, 0, family, OwnerPidConnections, 0);

    private unsafe void MatchProcessIds(int family, bool udp)
    {
        var size = 0;
        uint result = GetOwnerTable(null, ref size, family, udp);
        for (var attempt = 0; result == InsufficientBuffer && size <= 8 * 1024 * 1024 && attempt < 3; attempt++)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                size = buffer.Length;
                fixed (byte* table = buffer)
                {
                    result = GetOwnerTable(table, ref size, family, udp);
                }
                if (result == 0)
                {
                    if (udp)
                    {
                        ReadUdpOwners(buffer.AsSpan(0, size), family == IPv4);
                    }
                    else
                    {
                        ReadTcpOwners(buffer.AsSpan(0, size), family == IPv4);
                    }
                    return;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        if (result != 0)
        {
            throw new Win32Exception((int)result);
        }
    }

    private void ReadTcpOwners(ReadOnlySpan<byte> table, bool ipv4)
    {
        var rowSize = ipv4 ? 24 : 56;
        var count = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(table), (table.Length - 4) / rowSize);
        for (var i = 0; i < count; i++)
        {
            var row = table.Slice(4 + i * rowSize, rowSize);
            var pid = BinaryPrimitives.ReadInt32LittleEndian(row[(ipv4 ? 20 : 52)..]);
            if (pid <= 0)
            {
                continue;
            }
            var pair = ipv4
                ? new SocketPair(ReadMappedIPv4(row[4..]), ReadMappedIPv4(row[12..]),
                    BinaryPrimitives.ReadUInt16BigEndian(row[8..]), BinaryPrimitives.ReadUInt16BigEndian(row[16..]))
                : new SocketPair(BinaryPrimitives.ReadUInt128BigEndian(row), BinaryPrimitives.ReadUInt128BigEndian(row[24..]),
                    BinaryPrimitives.ReadUInt16BigEndian(row[20..]), BinaryPrimitives.ReadUInt16BigEndian(row[44..]));
            if (_tcpOwners.ContainsKey(pair))
            {
                _tcpOwners[pair] = pid;
            }
        }
    }

    private void ReadUdpOwners(ReadOnlySpan<byte> table, bool ipv4)
    {
        var rowSize = ipv4 ? 12 : 28;
        var count = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(table), (table.Length - 4) / rowSize);
        for (var i = 0; i < count; i++)
        {
            var row = table.Slice(4 + i * rowSize, rowSize);
            var pid = BinaryPrimitives.ReadInt32LittleEndian(row[(ipv4 ? 8 : 24)..]);
            if (pid <= 0)
            {
                continue;
            }

            var endpoint = new SocketEndpoint(ipv4 ? ReadMappedIPv4(row) : BinaryPrimitives.ReadUInt128BigEndian(row),
                BinaryPrimitives.ReadUInt16BigEndian(row[(ipv4 ? 4 : 20)..]));
            if (!_udpOwners.TryAdd(endpoint, pid) && _udpOwners[endpoint] != pid)
            {
                _udpOwners[endpoint] = -1;
            }
        }
    }

    private static UInt128 ReadMappedIPv4(ReadOnlySpan<byte> address)
        => MappedIPv4Wildcard | BinaryPrimitives.ReadUInt32BigEndian(address);

    private static string? GetProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
        catch (Win32Exception)
        {
            return "Unknown process";
        }
    }

    [LibraryImport("iphlpapi.dll")]
    private static unsafe partial uint GetExtendedTcpTable(byte* table, ref int size, int sort, int family, uint tableClass, uint reserved);

    [LibraryImport("iphlpapi.dll")]
    private static unsafe partial uint GetExtendedUdpTable(byte* table, ref int size, int sort, int family, uint tableClass, uint reserved);

    private readonly record struct SocketEndpoint(UInt128 Address, ushort Port);

    private readonly record struct SocketPair(UInt128 ClientAddress, UInt128 ProxyAddress, ushort ClientPort, ushort ProxyPort);
}

internal sealed record DownloadRow(string ProcessName, int? Pid, double BytesPerSecond)
{
    public string Rate => BytesPerSecond switch
    {
        >= 1024 * 1024 * 1024 => $"{BytesPerSecond / (1024 * 1024 * 1024):0.0} GiB/s",
        >= 1024 * 1024 => $"{BytesPerSecond / (1024 * 1024):0.0} MiB/s",
        >= 1024 => $"{BytesPerSecond / 1024:0.0} KiB/s",
        _ => $"{BytesPerSecond:0} B/s",
    };
}
