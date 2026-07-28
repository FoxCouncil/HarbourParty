// Captain Party - a Captain of Industry mod.
// Copyright (c) 2023-2026 Fox. Licensed under COI-Open 1.0; see LICENSE.
// https://www.captain-of-industry.com/modding-policy

using System;
using System.IO;
using System.Text;

namespace CaptainParty.Protocol
{
    /// <summary>
    /// Length-prefixed message framing over a byte stream.
    /// </summary>
    /// <remarks>
    /// TCP is a stream, not a sequence of messages: a single read can return half a message or three of them.
    /// Every message is therefore written as a 4-byte little-endian length followed by exactly that many bytes,
    /// and reads always drain the full declared length before handing anything up.
    /// </remarks>
    public static class Wire
    {
        /// <summary>
        /// Refuse absurd lengths rather than trying to allocate them. A desynchronised or hostile stream shows up
        /// as a garbage length prefix, and without this that becomes an out-of-memory crash instead of an error.
        /// </summary>
        public const int MAX_FRAME_BYTES = 32 * 1024 * 1024;

        public static void WriteFrame(Stream stream, byte[] payload)
        {
            if (payload.Length > MAX_FRAME_BYTES)
            {
                throw new InvalidDataException($"Frame of {payload.Length} bytes exceeds the {MAX_FRAME_BYTES} byte limit.");
            }

            var header = new byte[4];
            writeInt32(header, 0, payload.Length);

            stream.Write(header, 0, header.Length);
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }

        /// <summary>
        /// Reads one whole frame, or returns null if the peer closed the connection cleanly at a frame boundary.
        /// </summary>
        public static byte[] ReadFrame(Stream stream)
        {
            var header = new byte[4];

            if (!tryReadExactly(stream, header, 4))
            {
                return null;
            }

            var length = readInt32(header, 0);

            if (length < 0 || length > MAX_FRAME_BYTES)
            {
                throw new InvalidDataException($"Frame length {length} is out of range; the stream is out of sync.");
            }

            var payload = new byte[length];

            // A closed connection mid-frame is a truncation, not a clean shutdown, so this is an error.
            if (!tryReadExactly(stream, payload, length))
            {
                throw new EndOfStreamException($"Stream ended {length} bytes into a frame.");
            }

            return payload;
        }

        /// <summary>
        /// Fills the buffer with exactly <paramref name="count"/> bytes. Returns false only when the stream ends
        /// before any byte is read, which is the one case that means "closed cleanly" rather than "truncated".
        /// </summary>
        private static bool tryReadExactly(Stream stream, byte[] buffer, int count)
        {
            var offset = 0;

            while (offset < count)
            {
                var read = stream.Read(buffer, offset, count - offset);

                if (read <= 0)
                {
                    if (offset == 0)
                    {
                        return false;
                    }

                    throw new EndOfStreamException($"Stream ended after {offset} of {count} expected bytes.");
                }

                offset += read;
            }

            return true;
        }

        private static void writeInt32(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        private static int readInt32(byte[] buffer, int offset)
        {
            return buffer[offset]
                | (buffer[offset + 1] << 8)
                | (buffer[offset + 2] << 16)
                | (buffer[offset + 3] << 24);
        }
    }

    /// <summary>
    /// Minimal little-endian writer for message bodies. Deliberately hand-rolled: the payload shapes are tiny and
    /// fixed, and a dependency-free format keeps the wire identical on every runtime the peers might run on.
    /// </summary>
    public sealed class WireWriter
    {
        private readonly MemoryStream m_stream = new MemoryStream();

        public void WriteByte(byte value)
        {
            m_stream.WriteByte(value);
        }

        public void WriteInt32(int value)
        {
            m_stream.WriteByte((byte)value);
            m_stream.WriteByte((byte)(value >> 8));
            m_stream.WriteByte((byte)(value >> 16));
            m_stream.WriteByte((byte)(value >> 24));
        }

        public void WriteInt64(long value)
        {
            for (var i = 0; i < 8; ++i)
            {
                m_stream.WriteByte((byte)(value >> (i * 8)));
            }
        }

        public void WriteString(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);

            WriteInt32(bytes.Length);
            m_stream.Write(bytes, 0, bytes.Length);
        }

        public void WriteBytes(byte[] value)
        {
            var bytes = value ?? Array.Empty<byte>();

            WriteInt32(bytes.Length);
            m_stream.Write(bytes, 0, bytes.Length);
        }

        public byte[] ToArray()
        {
            return m_stream.ToArray();
        }
    }

    /// <summary>
    /// Counterpart to <see cref="WireWriter"/>. Every read is bounds-checked so a malformed message surfaces as an
    /// exception on the receiving thread rather than silently returning nonsense.
    /// </summary>
    public sealed class WireReader
    {
        private readonly byte[] m_buffer;
        private int m_offset;

        public WireReader(byte[] buffer)
        {
            m_buffer = buffer;
        }

        public byte ReadByte()
        {
            require(1);

            return m_buffer[m_offset++];
        }

        public int ReadInt32()
        {
            require(4);

            var value = m_buffer[m_offset]
                | (m_buffer[m_offset + 1] << 8)
                | (m_buffer[m_offset + 2] << 16)
                | (m_buffer[m_offset + 3] << 24);

            m_offset += 4;

            return value;
        }

        public long ReadInt64()
        {
            require(8);

            long value = 0;

            for (var i = 0; i < 8; ++i)
            {
                value |= (long)m_buffer[m_offset + i] << (i * 8);
            }

            m_offset += 8;

            return value;
        }

        public string ReadString()
        {
            var length = ReadInt32();

            require(length);

            var value = Encoding.UTF8.GetString(m_buffer, m_offset, length);
            m_offset += length;

            return value;
        }

        public byte[] ReadBytes()
        {
            var length = ReadInt32();

            require(length);

            var value = new byte[length];
            Array.Copy(m_buffer, m_offset, value, 0, length);
            m_offset += length;

            return value;
        }

        private void require(int count)
        {
            if (count < 0 || m_offset + count > m_buffer.Length)
            {
                throw new InvalidDataException($"Malformed message: wanted {count} bytes at offset {m_offset} of {m_buffer.Length}.");
            }
        }
    }
}
