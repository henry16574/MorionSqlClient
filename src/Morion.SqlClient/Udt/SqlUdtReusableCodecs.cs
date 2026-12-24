using System;
using System.Buffers;
using System.ComponentModel;
using System.IO;
using System.Text;
using Microsoft.SqlServer.Server;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Thread-static reusable binary codecs and streams used by source-generated SQL UDT serializers
    /// to eliminate per-value <see cref="BinaryWriter"/>, <see cref="MemoryStream"/>, and counting stream allocations.
    /// Buffers exceeding <see cref="MaxRetainedBufferBytes"/> fall back to <see cref="ArrayPool{T}.Shared"/>
    /// to prevent permanent per-thread memory inflation on occasional large payloads.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class SqlUdtReusableCodecs
    {
        internal const int MaxRetainedBufferBytes = 64 * 1024;

        [ThreadStatic]
        private static ReusableCountingStream? t_countingStream;

        [ThreadStatic]
        private static ReusableMemoryWriteStream? t_writeStream;

        [ThreadStatic]
        private static ReusableBinaryWriter? t_writer;

        [ThreadStatic]
        private static BinaryReader? t_streamReader;

        [ThreadStatic]
        private static BinaryReader? t_bytesReader;

        public static void WriteBinary<T>(ref T value, BinaryWriter writer) where T : IBinarySerialize => value.Write(writer);

        public static void ReadBinary<T>(ref T value, BinaryReader reader) where T : IBinarySerialize => value.Read(reader);

        public static ReusableCountingStream RentCountingStream()
        {
            ReusableCountingStream? s = t_countingStream;
            if (s is not null)
            {
                t_countingStream = null;
            }
            else
            {
                s = new ReusableCountingStream();
            }
            s.Reset();
            return s;
        }

        public static void ReturnCountingStream(ReusableCountingStream stream)
        {
            if (stream is null) return;
            stream.Reset();
            t_countingStream = stream;
        }

        public static BinaryWriter RentWriter(Stream stream)
        {
            ReusableBinaryWriter? bw = t_writer;
            if (bw is not null)
            {
                t_writer = null;
                bw.Reset(stream);
            }
            else
            {
                bw = new ReusableBinaryWriter(stream);
            }
            return bw;
        }

        public static void ReturnWriter(BinaryWriter writer)
        {
            if (writer is ReusableBinaryWriter rbw)
            {
                rbw.Flush();
                rbw.Release();
                t_writer = rbw;
            }
        }

        public static BinaryReader RentReader(byte[] data)
        {
            BinaryReader? br = t_bytesReader;
            if (br is not null)
            {
                t_bytesReader = null;
                ((ReusableMemoryStream)br.BaseStream).Reset(data, data.Length);
            }
            else
            {
                var ms = new ReusableMemoryStream();
                ms.Reset(data, data.Length);
                br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            }
            return br;
        }

        public static BinaryReader RentSpanReader(ReadOnlySpan<byte> data)
        {
            BinaryReader? br = t_bytesReader;
            if (br is not null)
            {
                t_bytesReader = null;
                ((ReusableMemoryStream)br.BaseStream).ResetFromSpan(data);
            }
            else
            {
                var ms = new ReusableMemoryStream();
                ms.ResetFromSpan(data);
                br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            }
            return br;
        }

        public static void ReturnReader(BinaryReader reader)
        {
            if (reader is null) return;
            if (reader.BaseStream is ReusableMemoryStream ms)
            {
                ms.Release();
                t_bytesReader = reader;
            }
        }

        public static BinaryReader RentStreamReader(Stream stream)
        {
            BinaryReader? br = t_streamReader;
            if (br is not null)
            {
                t_streamReader = null;
                ((DelegatingReadStream)br.BaseStream).Reset(stream);
            }
            else
            {
                var ds = new DelegatingReadStream();
                ds.Reset(stream);
                br = new BinaryReader(ds, Encoding.UTF8, leaveOpen: true);
            }
            return br;
        }

        public static void ReturnStreamReader(BinaryReader reader)
        {
            if (reader is null) return;
            if (reader.BaseStream is DelegatingReadStream ds)
            {
                ds.Reset(Stream.Null);
                t_streamReader = reader;
            }
        }

        public static ReusableMemoryWriteStream RentWriteStream(int initialCapacity)
        {
            ReusableMemoryWriteStream? ms = t_writeStream;
            if (ms is not null)
            {
                t_writeStream = null;
            }
            else
            {
                ms = new ReusableMemoryWriteStream(Math.Clamp(initialCapacity, 64, MaxRetainedBufferBytes));
            }
            ms.Reset(initialCapacity);
            return ms;
        }

        public static void ReturnWriteStream(ReusableMemoryWriteStream stream)
        {
            if (stream is null) return;
            stream.ReleaseOversized();
            t_writeStream = stream;
        }

        private sealed class ReusableBinaryWriter : BinaryWriter
        {
            internal ReusableBinaryWriter(Stream output)
                : base(output, Encoding.UTF8, leaveOpen: true)
            {
            }

            internal void Reset(Stream output) => OutStream = output;

            internal void Release() => OutStream = Stream.Null;
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        public sealed class ReusableCountingStream : Stream
        {
            private long _len;

            internal void Reset() => _len = 0;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _len;
            public override long Position { get => _len; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => _len = value;
            public override void Write(byte[] buffer, int offset, int count) => _len += count;
            public override void Write(ReadOnlySpan<byte> buffer) => _len += buffer.Length;
            public override void WriteByte(byte value) => _len += 1;
        }

        private sealed class DelegatingReadStream : Stream
        {
            private Stream _inner = Stream.Null;

            internal void Reset(Stream inner) => _inner = inner;

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override int Read(Span<byte> buffer) => _inner.Read(buffer);
            public override int ReadByte() => _inner.ReadByte();
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        public sealed class ReusableMemoryStream : Stream
        {
            private byte[] _buffer = Array.Empty<byte>();
            private byte[]? _scratch;
            private byte[]? _rentedBuffer;
            private int _length;
            private int _pos;

            internal void Reset(byte[] data, int length)
            {
                ReleaseRented();
                _buffer = data;
                _length = length;
                _pos = 0;
            }

            internal void ResetFromSpan(ReadOnlySpan<byte> data)
            {
                ReleaseRented();
                byte[] buffer;
                if (data.Length <= MaxRetainedBufferBytes)
                {
                    if (_scratch is null || _scratch.Length < data.Length)
                    {
                        int targetSize = Math.Min(MaxRetainedBufferBytes, Math.Max(data.Length, 64));
                        _scratch = GC.AllocateUninitializedArray<byte>(targetSize);
                    }
                    buffer = _scratch;
                }
                else
                {
                    buffer = ArrayPool<byte>.Shared.Rent(data.Length);
                    _rentedBuffer = buffer;
                }

                data.CopyTo(buffer);
                _buffer = buffer;
                _length = data.Length;
                _pos = 0;
            }

            internal void Release()
            {
                ReleaseRented();
                _buffer = Array.Empty<byte>();
                _length = 0;
                _pos = 0;
            }

            private void ReleaseRented()
            {
                byte[]? rented = _rentedBuffer;
                if (rented is not null)
                {
                    _rentedBuffer = null;
                    ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                }
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _length;
            public override long Position
            {
                get => _pos;
                set
                {
                    if ((ulong)value > (ulong)_length) throw new ArgumentOutOfRangeException(nameof(value));
                    _pos = (int)value;
                }
            }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                int avail = _length - _pos;
                if (avail <= 0 || count <= 0) return 0;
                int n = Math.Min(avail, count);
                Buffer.BlockCopy(_buffer, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            public override int Read(Span<byte> buffer)
            {
                int avail = _length - _pos;
                if (avail <= 0 || buffer.IsEmpty) return 0;
                int n = Math.Min(avail, buffer.Length);
                _buffer.AsSpan(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }
            public override int ReadByte() => _pos < _length ? _buffer[_pos++] : -1;
            public override long Seek(long offset, SeekOrigin origin)
            {
                long next = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _pos + offset,
                    SeekOrigin.End => _length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin)),
                };
                if ((ulong)next > (ulong)_length) throw new IOException("Seek outside buffer.");
                _pos = (int)next;
                return next;
            }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        public sealed class ReusableMemoryWriteStream : Stream
        {
            private byte[] _retainedBuffer;
            private byte[] _buffer;
            private bool _isRented;
            private int _len;

            internal ReusableMemoryWriteStream(int capacity)
            {
                int capped = Math.Clamp(capacity, 64, MaxRetainedBufferBytes);
                _retainedBuffer = GC.AllocateUninitializedArray<byte>(capped);
                _buffer = _retainedBuffer;
            }

            internal void Reset(int minCapacity)
            {
                ReleaseOversized();
                _len = 0;
                if (minCapacity > _buffer.Length)
                {
                    GrowTo(minCapacity);
                }
            }

            internal void ReleaseOversized()
            {
                if (_isRented)
                {
                    ArrayPool<byte>.Shared.Return(_buffer, clearArray: false);
                    _buffer = _retainedBuffer;
                    _isRented = false;
                }
                _len = 0;
            }

            public byte[] ToArray()
            {
                if (_len == 0) return Array.Empty<byte>();
                byte[] arr = GC.AllocateUninitializedArray<byte>(_len);
                Buffer.BlockCopy(_buffer, 0, arr, 0, _len);
                return arr;
            }

            public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _len);

            private void EnsureRoom(int additional)
            {
                int needed = checked(_len + additional);
                if (needed > _buffer.Length)
                {
                    GrowTo(needed);
                }
            }

            private void GrowTo(int required)
            {
                if (required <= MaxRetainedBufferBytes && !_isRented)
                {
                    int newSize = Math.Min(MaxRetainedBufferBytes, Math.Max(required, _retainedBuffer.Length * 2));
                    byte[] next = GC.AllocateUninitializedArray<byte>(newSize);
                    if (_len > 0)
                    {
                        Buffer.BlockCopy(_buffer, 0, next, 0, _len);
                    }
                    _retainedBuffer = next;
                    _buffer = next;
                    return;
                }

                int rentedSize = _buffer.Length > (int.MaxValue / 2)
                    ? required
                    : Math.Max(required, _buffer.Length * 2);
                byte[] rented = ArrayPool<byte>.Shared.Rent(rentedSize);
                if (_len > 0)
                {
                    Buffer.BlockCopy(_buffer, 0, rented, 0, _len);
                }
                if (_isRented)
                {
                    ArrayPool<byte>.Shared.Return(_buffer, clearArray: false);
                }
                _buffer = rented;
                _isRented = true;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _len;
            public override long Position { get => _len; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count)
            {
                EnsureRoom(count);
                Buffer.BlockCopy(buffer, offset, _buffer, _len, count);
                _len += count;
            }
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                EnsureRoom(buffer.Length);
                buffer.CopyTo(_buffer.AsSpan(_len));
                _len += buffer.Length;
            }
            public override void WriteByte(byte value)
            {
                EnsureRoom(1);
                _buffer[_len++] = value;
            }
        }
    }
}
