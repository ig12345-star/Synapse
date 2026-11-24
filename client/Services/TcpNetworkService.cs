using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace client.Services;

public class TcpNetworkService
{
    private const byte PacketTypeJson = 1;
    private const byte PacketTypeBinaryFrame = 2;
    private const int MaxPacketSize = 10 * 1024 * 1024;

    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public string LocalSessionId { get; set; } = string.Empty;

    public event Action<byte[]>? OnDataReceived;
    public event Action<byte[]>? OnBinaryFrameReceived;

    public async Task ConnectAsync(string ip, int port)
    {
        if (_client != null && _client.Connected)
            return;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();

        _client = new TcpClient();
        await _client.ConnectAsync(ip, port);
        _stream = _client.GetStream();

        _ = ListenLoopAsync(_cts.Token);
    }

    public Task SendAsync(byte[] data)
    {
        return SendPacketAsync(PacketTypeJson, data);
    }

    public Task SendBinaryFrameAsync(byte[] frameData)
    {
        return SendPacketAsync(PacketTypeBinaryFrame, frameData);
    }

    private async Task SendPacketAsync(byte packetType, byte[] payload)
    {
        if (_stream == null || _client == null || !_client.Connected)
            throw new InvalidOperationException("Not connected to server.");

        await _writeLock.WaitAsync();
        try
        {
            byte[] header = new byte[5];
            byte[] lengthBytes = BitConverter.GetBytes(payload.Length);
            Buffer.BlockCopy(lengthBytes, 0, header, 0, 4);
            header[4] = packetType;

            await _stream.WriteAsync(header, 0, 5);
            if (payload.Length > 0)
            {
                await _stream.WriteAsync(payload, 0, payload.Length);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            int bytesRead = await stream.ReadAsync(buffer, totalRead, count - totalRead, ct);
            if (bytesRead == 0) return false;
            totalRead += bytesRead;
        }
        return true;
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        if (_stream == null) return;
        byte[] headerBuffer = new byte[5];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool hasHeader = await ReadExactAsync(_stream, headerBuffer, 5, ct);
                if (!hasHeader) break;

                int payloadLength = BitConverter.ToInt32(headerBuffer, 0);
                byte packetType = headerBuffer[4];

                if (payloadLength < 0 || payloadLength > MaxPacketSize) break;

                byte[] payload = new byte[payloadLength];
                if (payloadLength > 0)
                {
                    bool hasPayload = await ReadExactAsync(_stream, payload, payloadLength, ct);
                    if (!hasPayload) break;
                }

                if (packetType == PacketTypeJson)
                {
                    OnDataReceived?.Invoke(payload);
                }
                else if (packetType == PacketTypeBinaryFrame)
                {
                    OnBinaryFrameReceived?.Invoke(payload);
                }
            }
        }
        catch
        {
            // החיבור נסגר או בוטל
        }
    }

    public void Disconnect()
    {
        _cts?.Cancel();
        _stream?.Close();
        _client?.Close();
        _stream = null;
        _client = null;
    }
}