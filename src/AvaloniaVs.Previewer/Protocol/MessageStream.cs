using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaVs.Previewer.Protocol
{
    /// <summary>
    /// Framing used by Avalonia's tcp-bson transport: [int32 LE body length][16 byte .NET Guid][BSON body].
    /// Equivalent to AvaloniaRider's MessageHeader / BsonStreamReader / BsonStreamWriter. On .NET the Guid
    /// byte layout is native (Guid.ToByteArray), so none of the Java UUID byte juggling is required.
    /// </summary>
    internal sealed class MessageStream
    {
        private const int HeaderSize = 20;
        private const int MaxMessageSize = 512 * 1024 * 1024;

        private readonly Stream _stream;
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);

        public MessageStream(Stream stream) => _stream = stream;

        /// <summary>Reads the next message. Returns (Guid.Empty, null) on a clean end of stream.</summary>
        public async Task<(Guid TypeId, AvaloniaMessage? Message)> ReadAsync(CancellationToken ct)
        {
            var header = new byte[HeaderSize];
            if (!await ReadExactlyAsync(header, ct).ConfigureAwait(false))
                return (Guid.Empty, null);

            var length = BitConverter.ToInt32(header, 0);
            if (length < 0 || length > MaxMessageSize)
                throw new InvalidDataException($"Invalid designer message length: {length}");
            var guidBytes = new byte[16];
            Buffer.BlockCopy(header, 4, guidBytes, 0, 16);
            var typeId = new Guid(guidBytes);

            var body = new byte[length];
            if (!await ReadExactlyAsync(body, ct).ConfigureAwait(false))
                throw new EndOfStreamException("Designer connection closed in the middle of a message.");

            return (typeId, IncomingMessageDecoder.Decode(typeId, body));
        }

        public async Task WriteAsync(OutgoingMessage message, CancellationToken ct)
        {
            var body = Bson.Write(message.ToBson());
            var frame = new byte[HeaderSize + body.Length];
            Buffer.BlockCopy(BitConverter.GetBytes(body.Length), 0, frame, 0, 4);
            Buffer.BlockCopy(message.TypeId.ToByteArray(), 0, frame, 4, 16);
            Buffer.BlockCopy(body, 0, frame, HeaderSize, body.Length);

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(frame, 0, frame.Length, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task<bool> ReadExactlyAsync(byte[] buffer, CancellationToken ct)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await _stream.ReadAsync(buffer, offset, buffer.Length - offset, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    if (offset == 0) return false;
                    throw new EndOfStreamException();
                }
                offset += read;
            }
            return true;
        }
    }
}
