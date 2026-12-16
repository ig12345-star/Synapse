using System.Buffers.Binary;

namespace SharedModels;

public static class TcpFraming
{
    private const int MaxMessageSize = 1024 * 1024;

    public static async Task WriteAsync(
        Stream stream,
        byte[] data,
        CancellationToken token = default)
    {
        if (data.Length == 0 || data.Length > MaxMessageSize)
            throw new InvalidDataException("Invalid message size.");

        byte[] header = new byte[4];

        BinaryPrimitives.WriteInt32BigEndian(
            header, data.Length);

        await stream.WriteAsync(header, token);
        await stream.WriteAsync(data, token);
        await stream.FlushAsync(token);
    }

    public static async Task<byte[]?> ReadAsync(
        Stream stream,
        CancellationToken token = default)
    {
        byte[] header = new byte[4];

        int bytesRead = await stream.ReadAsync(
            header.AsMemory(0, 1), token);

        if (bytesRead == 0)
            return null;

        await stream.ReadExactlyAsync(
            header.AsMemory(1), token);

        int length = BinaryPrimitives.ReadInt32BigEndian(header);

        if (length <= 0 || length > MaxMessageSize)
            throw new InvalidDataException("Invalid message size.");

        byte[] data = new byte[length];

        await stream.ReadExactlyAsync(data, token);

        return data;
    }
}