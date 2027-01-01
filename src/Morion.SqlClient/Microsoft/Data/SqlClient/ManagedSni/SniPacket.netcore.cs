// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET
 // #define TRACE_HISTORY // this is used for advanced debugging when you need to trace the entire lifetime of a single packet, be very careful with it

using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Utilities;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    /// <summary>
    /// SNI Packet
    /// </summary>
    internal sealed class SniPacket
    {
        private int _dataLength; // the length of the data in the data segment, advanced by Append-ing data, does not include smux header length
        private int _dataCapacity; // the total capacity requested, if the array is rented this may be less than the _data.Length, does not include smux header length
        private int _dataOffset; // the start point of the data in the data segment, advanced by Take-ing data
        private int _headerLength; // the amount of space at the start of the array reserved for the smux header, this is zeroed in SetHeader
                                   // _headerOffset is not needed because it is always 0
        private int _highWaterLength; // maximum written offset since last Array.Clear so connection-private buffers only clear once on return
        private bool _isActive;
        private bool _isPinnedBuffer;
        private bool _isHybridLargeBuffer;
        private byte[] _data;
        private SniAsyncCallback _asyncIOCompletionCallback;
        private readonly Action _onReadCompleted;
        private readonly Action _onWriteCompleted;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _readAwaiter;
        private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _writeAwaiter;
        private SniAsyncCallback _pendingWriteCallback;
        private SniProviders _asyncProvider;
        private SniError _queuedError;
        private static readonly WaitCallback s_invokeReadError = static state =>
        {
            var pkt = (SniPacket)state;
            SniLoadHandle.LastError = pkt._queuedError;
            pkt._queuedError = null;
            pkt.InvokeAsyncIOCompletionCallback(TdsEnums.SNI_ERROR);
        };
        private static readonly WaitCallback s_invokeWriteSuccess = static state => ((SniPacket)state).InvokePendingWriteCallback(TdsEnums.SNI_SUCCESS);
        private static readonly WaitCallback s_invokeWriteError = static state =>
        {
            var pkt = (SniPacket)state;
            SniLoadHandle.LastError = pkt._queuedError;
            pkt._queuedError = null;
            pkt.InvokePendingWriteCallback(TdsEnums.SNI_ERROR);
        };
        internal readonly int _id;  // in debug mode every packet is assigned a unique id so that the entire lifetime can be tracked when debugging
        internal readonly SniHandle _owner; // used in debug builds to check that packets are being returned to the correct pool

#if DEBUG
        /// refcount = 0 means that a packet should only exist in the pool
        /// refcount = 1 means that a packet is active
        /// refcount > 1 means that a packet has been reused in some way and is a serious error
        internal int _refCount;
        internal string _traceTag; // used in debug builds to assist tracing what steps the packet has been through

#if TRACE_HISTORY
        [DebuggerDisplay("{Action.ToString(),nq}")]
        internal struct History
        {
            public enum Direction
            {
                Rent = 0,
                Return = 1,
            }

            public Direction Action;
            public int RefCount;
            public string Stack;
        }

        internal List<History> _history = null;
#endif

        /// <summary>
        /// uses the packet refcount in debug mode to identify if the packet is considered active
        /// it is an error to use a packet which is not active in any function outside the pool implementation
        /// </summary>
        public bool IsActive => _refCount == 1;

        // the finalizer is only included in debug builds and is used to ensure that all packets are correctly recycled
        // it is not an error if a packet is dropped but it is undesirable so all efforts should be made to make sure we
        // do not drop them for the GC to pick up
        ~SniPacket()
        {
            if (_isActive)
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.ERR, "Finalizer called for unreleased SNIPacket, Connection Id {0}, Packet Id {1}, _refCount {2}, DataLeft {3}, tag {4}", args0: _owner?.ConnectionId, args1: _id, args2: _refCount, args3: DataLeft, args4: _traceTag);
            }
        }

#endif

        public SniPacket(SniHandle owner, int id)
        {
#if DEBUG && TRACE_HISTORY
            _history = new List<History>();
#endif
            _id = id;
            _owner = owner;
            _onReadCompleted = OnReadCompleted;
            _onWriteCompleted = OnWriteCompleted;
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} instantiated,", args0: _owner?.ConnectionId, args1: _id);
        }

        /// <summary>
        /// Length of data left to process
        /// </summary>
        public int DataLeft => (_dataLength - _dataOffset);

        /// <summary>
        /// Indicates that the packet should be sent out of band bypassing the normal send-receive lock
        /// </summary>
        public bool IsOutOfBand { get; set; }

        /// <summary>
        /// Length of data
        /// </summary>
        public int Length => _dataLength;

        /// <summary>
        /// Packet validity
        /// </summary>
        public bool IsInvalid => !_isActive || _data is null;

        public bool ClearOnRelease { get; set; }

        public int ReservedHeaderSize => _headerLength;

        public bool HasAsyncIOCompletionCallback => _asyncIOCompletionCallback is not null;

        internal bool IsPinnedBuffer => _isPinnedBuffer;
        internal byte[] RawBuffer => _data;
        internal int RawHeaderLength => _headerLength;
        internal int RawDataCapacity => _dataCapacity;

        internal void SetLengthFromDirectRead(int bytesRead) => _dataLength = bytesRead;

        internal bool TryTakeContiguousSlice(int size, out byte[] buffer, out int offset)
        {
            if (size > 0 && (_dataLength - _dataOffset) >= size)
            {
                buffer = _data;
                offset = _headerLength + _dataOffset;
                _dataOffset += size;
                return true;
            }
            buffer = null;
            offset = 0;
            return false;
        }

        internal void AppendSlice(byte[] source, int sourceOffset, int size)
        {
            Buffer.BlockCopy(source, sourceOffset, _data, _headerLength + _dataLength, size);
            _dataLength += size;
        }

        /// <summary>
        /// Set async receive callback
        /// </summary>
        /// <param name="asyncIOCompletionCallback">Completion callback</param>
        public void SetAsyncIOCompletionCallback(SniAsyncCallback asyncIOCompletionCallback) => _asyncIOCompletionCallback = asyncIOCompletionCallback;

        /// <summary>
        /// Invoke the receive callback
        /// </summary>
        /// <param name="sniErrorCode">SNI error</param>
        public void InvokeAsyncIOCompletionCallback(uint sniErrorCode) => _asyncIOCompletionCallback(this, sniErrorCode);

        /// <summary>
        /// Allocate space for data
        /// </summary>
        /// <param name="headerLength">Length of packet header</param>
        /// <param name="dataLength">Length of byte array to be allocated</param>
        public void Allocate(int headerLength, int dataLength) =>
            Allocate(headerLength, dataLength, preferPinned: false);

        public void Allocate(int headerLength, int dataLength, bool preferPinned)
        {
            int required = headerLength + dataLength;
            bool canPinOnPoh = preferPinned && required < HybridLargeIoBufferPool.LohThresholdBytes;
            if (_data == null || _data.Length < required || (canPinOnPoh && !_isPinnedBuffer))
            {
                if (_data != null)
                {
                    int clearLen = Math.Min(_highWaterLength, _data.Length);
                    if (clearLen > 0)
                    {
                        Array.Clear(_data, 0, clearLen);
                    }
                    if (_isHybridLargeBuffer)
                    {
                        HybridLargeIoBufferPool.ReturnLarge(_data, clearLength: 0);
                    }
                    else if (!_isPinnedBuffer)
                    {
                        ArrayPool<byte>.Shared.Return(_data, clearArray: false);
                    }
                }
                if (required >= HybridLargeIoBufferPool.LohThresholdBytes)
                {
                    _data = HybridLargeIoBufferPool.RentLarge(required);
                    _isPinnedBuffer = false;
                    _isHybridLargeBuffer = true;
                }
                else if (canPinOnPoh)
                {
                    _data = GC.AllocateUninitializedArray<byte>(Math.Max(required, 8192), pinned: true);
                    _isPinnedBuffer = true;
                    _isHybridLargeBuffer = false;
                }
                else
                {
                    _data = ArrayPool<byte>.Shared.Rent(required);
                    _isPinnedBuffer = false;
                    _isHybridLargeBuffer = false;
                }
                _highWaterLength = 0;
            }
            _dataCapacity = dataLength;
            _dataLength = 0;
            _dataOffset = 0;
            _headerLength = headerLength;
            ClearOnRelease = false;
            _isActive = true;
#if DEBUG
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} allocated with _headerLength {2}, _dataCapacity {3}", args0: _owner?.ConnectionId, args1: _id, args2: _headerLength, args3: _dataCapacity);
#endif
        }

        /// <summary>
        /// Read packet data into a buffer without removing it from the packet
        /// </summary>
        /// <param name="buffer">Buffer</param>
        /// <param name="dataSize">Number of bytes read from the packet into the buffer</param>
        public void GetData(byte[] buffer, ref int dataSize)
        {
            Buffer.BlockCopy(_data, _headerLength, buffer, 0, _dataLength);
            dataSize = _dataLength;
        }

        /// <summary>
        /// Take data from another packet
        /// </summary>
        /// <param name="packet">Packet</param>
        /// <param name="size">Data to take</param>
        /// <returns>Amount of data taken</returns>
        public int TakeData(SniPacket packet, int size)
        {
            int dataSize = TakeData(packet._data, packet._headerLength + packet._dataLength, size);
            packet._dataLength += dataSize;
#if DEBUG
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} took data from Packet Id {2} dataSize {3}, _dataLength {4}", args0: _owner?.ConnectionId, args1: _id, args2: packet?._id, args3: dataSize, args4: packet._dataLength);
#endif
            return dataSize;
        }

        /// <summary>
        /// Append data
        /// </summary>
        /// <param name="data">Data</param>
        /// <param name="size">Size</param>
        public void AppendData(byte[] data, int size)
        {
            Buffer.BlockCopy(data, 0, _data, _headerLength + _dataLength, size);
            _dataLength += size;
#if DEBUG
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} was appended with size {2}, _dataLength {3}", args0: _owner?.ConnectionId, args1: _id, args2: size, args3: _dataLength);
#endif
        }

        /// <summary>
        /// Read data from the packet into the buffer at dataOffset for size and then remove that data from the packet
        /// </summary>
        /// <param name="buffer">Buffer</param>
        /// <param name="dataOffset">Data offset to write data at</param>
        /// <param name="size">Number of bytes to read from the packet into the buffer</param>
        /// <returns></returns>
        public int TakeData(byte[] buffer, int dataOffset, int size)
        {
            if (_dataOffset >= _dataLength)
            {
                return 0;
            }

            if (_dataOffset + size > _dataLength)
            {
                size = _dataLength - _dataOffset;
            }

            Buffer.BlockCopy(_data, _headerLength + _dataOffset, buffer, dataOffset, size);
            _dataOffset += size;
#if DEBUG
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} took data size {2}, _dataLength {3}, _dataOffset {4}", args0: _owner?.ConnectionId, args1: _id, args2: size, args3: _dataLength, args4: _dataOffset);
#endif
            return size;
        }

        public Span<byte> GetHeaderBuffer(int headerSize)
        {
            Debug.Assert(_dataOffset == 0, "requested packet header buffer from partially consumed packet");
            Debug.Assert(headerSize > 0, "requested packet header buffer of 0 length");
            Debug.Assert(_headerLength == headerSize, "requested packet header of headerSize which is not equal to the _headerSize reservation");
            return _data.AsSpan(0, headerSize);
        }

        public void SetHeaderActive()
        {
            Debug.Assert(_headerLength > 0, "requested to set header active when it is not reserved or is already active");
            _dataCapacity += _headerLength;
            _dataLength += _headerLength;
            _headerLength = 0;
#if DEBUG
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} _dataLength {2} header set to active.", args0: _owner?.ConnectionId, args1: _id, args2: _dataLength);
#endif
        }

        /// <summary>
        /// Reset packet state while retaining its connection-private buffer in the handle pool.
        /// </summary>
        public void ResetForPool()
        {
            if (_data != null)
            {
                int used = _headerLength + _dataLength;
                if (used > _highWaterLength)
                {
                    _highWaterLength = used;
                }
                if (ClearOnRelease && _highWaterLength > 0)
                {
                    Array.Clear(_data, 0, Math.Min(_highWaterLength, _data.Length));
                    _highWaterLength = 0;
                }
            }
#if DEBUG
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} _headerLength {2} and _dataLength {3} reset for pool.", args0: _owner?.ConnectionId, args1: _id, args2: _headerLength, args3: _dataLength);
#endif
            _isActive = false;
            _dataCapacity = 0;
            _dataLength = 0;
            _dataOffset = 0;
            _headerLength = 0;
            _asyncIOCompletionCallback = null;
            _readAwaiter = default;
            _writeAwaiter = default;
            _pendingWriteCallback = null;
            _queuedError = null;
            IsOutOfBand = false;
            ClearOnRelease = false;
        }

        /// <summary>
        /// Release packet and return its buffer to ArrayPool after clearing touched bytes.
        /// </summary>
        public void Release()
        {
            if (_data != null)
            {
                int clearLen = Math.Max(_highWaterLength, _headerLength + _dataLength);
                if (clearLen > 0)
                {
                    Array.Clear(_data, 0, Math.Min(clearLen, _data.Length));
                }
                if (_isHybridLargeBuffer)
                {
                    HybridLargeIoBufferPool.ReturnLarge(_data, clearLength: 0);
                }
                else if (!_isPinnedBuffer)
                {
                    ArrayPool<byte>.Shared.Return(_data, clearArray: false);
                }

                _data = null;
                _isPinnedBuffer = false;
                _isHybridLargeBuffer = false;
                _highWaterLength = 0;
            }
#if DEBUG
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} _headerLength {2} and _dataLength {3} released.", args0: _owner?.ConnectionId, args1: _id, args2: _headerLength, args3: _dataLength);
#endif
            _isActive = false;
            _dataCapacity = 0;
            _dataLength = 0;
            _dataOffset = 0;
            _headerLength = 0;
            _asyncIOCompletionCallback = null;
            _readAwaiter = default;
            _writeAwaiter = default;
            _pendingWriteCallback = null;
            _queuedError = null;
            IsOutOfBand = false;
            ClearOnRelease = false;
        }

        /// <summary>
        /// Read data from a stream synchronously
        /// </summary>
        /// <param name="stream">Stream to read from</param>
        public void ReadFromStream(Stream stream)
        {
            _dataLength = stream.Read(_data, _headerLength, _dataCapacity);
#if DEBUG
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} _dataLength {2} read from stream.", args0: _owner?.ConnectionId, args1: _id, args2: _dataLength);
#endif
        }

        /// <summary>
        /// Read data from a stream asynchronously using ValueTask fast-path when buffered data is already available.
        /// </summary>
        public bool TryReadFromStreamAsync(Stream stream, SniProviders provider, bool allowSyncCompletion, out uint syncStatus)
        {
            ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter awaiter;
            try
            {
                ValueTask<int> vt = stream.ReadAsync(_data.AsMemory(_headerLength, _dataCapacity), CancellationToken.None);
                if (vt.IsCompletedSuccessfully)
                {
                    int bytesRead = vt.Result;
                    _dataLength = bytesRead;
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} _dataLength {2} read from stream.", args0: _owner?.ConnectionId, args1: _id, args2: _dataLength);
                    if (bytesRead == 0)
                    {
                        SniError err = new SniError(provider, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                        SniLoadHandle.LastError = err;
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.ERR, "Connection Id {0}, No data read from stream, connection was terminated.", args0: _owner?.ConnectionId);
                        if (allowSyncCompletion)
                        {
                            syncStatus = TdsEnums.SNI_ERROR;
                            return true;
                        }

                        _queuedError = err;
                        ThreadPool.UnsafeQueueUserWorkItem(s_invokeReadError, this);
                        syncStatus = TdsEnums.SNI_SUCCESS_IO_PENDING;
                        return false;
                    }

                    if (allowSyncCompletion)
                    {
                        syncStatus = TdsEnums.SNI_SUCCESS;
                        return true;
                    }

                    ThreadPool.UnsafeQueueUserWorkItem(static state => ((SniPacket)state).InvokeAsyncIOCompletionCallback(TdsEnums.SNI_SUCCESS), this);
                    syncStatus = TdsEnums.SNI_SUCCESS_IO_PENDING;
                    return false;
                }

                if (vt.IsCompleted)
                {
                    int bytesRead = vt.GetAwaiter().GetResult();
                    _dataLength = bytesRead;
                    if (bytesRead == 0)
                    {
                        SniError err = new SniError(provider, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                        SniLoadHandle.LastError = err;
                        if (allowSyncCompletion)
                        {
                            syncStatus = TdsEnums.SNI_ERROR;
                            return true;
                        }
                        _queuedError = err;
                        ThreadPool.UnsafeQueueUserWorkItem(s_invokeReadError, this);
                        syncStatus = TdsEnums.SNI_SUCCESS_IO_PENDING;
                        return false;
                    }
                    if (allowSyncCompletion)
                    {
                        syncStatus = TdsEnums.SNI_SUCCESS;
                        return true;
                    }
                    ThreadPool.UnsafeQueueUserWorkItem(static state => ((SniPacket)state).InvokeAsyncIOCompletionCallback(TdsEnums.SNI_SUCCESS), this);
                    syncStatus = TdsEnums.SNI_SUCCESS_IO_PENDING;
                    return false;
                }

                awaiter = vt.ConfigureAwait(false).GetAwaiter();
            }
            catch (Exception e)
            {
                SniError err = new SniError(provider, SniCommon.InternalExceptionError, e);
                SniLoadHandle.LastError = err;
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.ERR, "Connection Id {0}, Internal Exception occurred while reading data: {1}", args0: _owner?.ConnectionId, args1: e?.Message);
                if (allowSyncCompletion)
                {
                    syncStatus = TdsEnums.SNI_ERROR;
                    return true;
                }
                _queuedError = err;
                ThreadPool.UnsafeQueueUserWorkItem(s_invokeReadError, this);
                syncStatus = TdsEnums.SNI_SUCCESS_IO_PENDING;
                return false;
            }

            // Schedule outside try/catch so an inline continuation exception never returns SNI_ERROR
            // and causes callers to double-return the packet or double-decrement _pendingCallbacks.
            _asyncProvider = provider;
            _readAwaiter = awaiter;
            _readAwaiter.UnsafeOnCompleted(_onReadCompleted);
            syncStatus = TdsEnums.SNI_SUCCESS_IO_PENDING;
            return false;
        }

        private void OnReadCompleted()
        {
            ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter awaiter = _readAwaiter;
            SniProviders provider = _asyncProvider;
            _readAwaiter = default;

            bool error = false;
            try
            {
                int bytesRead = awaiter.GetResult();
                _dataLength = bytesRead;
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} _dataLength {2} read from stream.", args0: _owner?.ConnectionId, args1: _id, args2: _dataLength);
                if (bytesRead == 0)
                {
                    SniLoadHandle.LastError = new SniError(provider, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.ERR, "Connection Id {0}, No data read from stream, connection was terminated.", args0: _owner?.ConnectionId);
                    error = true;
                }
            }
            catch (Exception e)
            {
                SniLoadHandle.LastError = new SniError(provider, SniCommon.InternalExceptionError, e);
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.ERR, "Connection Id {0}, Internal Exception occurred while reading data: {1}", args0: _owner?.ConnectionId, args1: e?.Message);
                error = true;
            }

            InvokeAsyncIOCompletionCallback(error ? TdsEnums.SNI_ERROR : TdsEnums.SNI_SUCCESS);
        }

        /// <summary>
        /// Write data to a stream synchronously
        /// </summary>
        /// <param name="stream">Stream to write to</param>
        public void WriteToStream(Stream stream)
        {
            stream.Write(_data, _headerLength, _dataLength);
#if DEBUG
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} _dataLength {2} written to stream.", args0: _owner?.ConnectionId, args1: _id, args2: _dataLength);
#endif
        }

        /// <summary>
        /// Write data to a stream asynchronously using ValueTask fast-path when transport accepts data immediately.
        /// </summary>
        public uint TryWriteToStreamAsync(Stream stream, SniAsyncCallback callback, SniProviders provider, bool allowSyncCompletion)
        {
            ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter;
            try
            {
                ValueTask vt = stream.WriteAsync(_data.AsMemory(_headerLength, _dataLength), CancellationToken.None);
                if (vt.IsCompletedSuccessfully || vt.IsCompleted)
                {
                    vt.GetAwaiter().GetResult();
#if DEBUG
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} _dataLength {2} written to stream.", args0: _owner?.ConnectionId, args1: _id, args2: _dataLength);
#endif
                    if (allowSyncCompletion)
                    {
                        return TdsEnums.SNI_SUCCESS;
                    }

                    _pendingWriteCallback = callback;
                    ThreadPool.UnsafeQueueUserWorkItem(s_invokeWriteSuccess, this);
                    return TdsEnums.SNI_SUCCESS_IO_PENDING;
                }

                awaiter = vt.ConfigureAwait(false).GetAwaiter();
            }
            catch (Exception e)
            {
                SniError err = new SniError(provider, SniCommon.InternalExceptionError, e);
                SniLoadHandle.LastError = err;
#if DEBUG
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.ERR, "Connection Id {0}, Internal Exception occurred while writing data: {1}", args0: _owner?.ConnectionId, args1: e?.Message);
#endif
                if (allowSyncCompletion)
                {
                    return TdsEnums.SNI_ERROR;
                }

                _queuedError = err;
                _pendingWriteCallback = callback;
                ThreadPool.UnsafeQueueUserWorkItem(s_invokeWriteError, this);
                return TdsEnums.SNI_SUCCESS_IO_PENDING;
            }

            // Schedule outside try/catch so an exception thrown by a synchronously-completed inline callback
            // never returns SNI_ERROR and triggers a double ReturnPacket on the caller side.
            _pendingWriteCallback = callback;
            _asyncProvider = provider;
            _writeAwaiter = awaiter;
            _writeAwaiter.UnsafeOnCompleted(_onWriteCompleted);
            return TdsEnums.SNI_SUCCESS_IO_PENDING;
        }

        private void InvokePendingWriteCallback(uint status)
        {
            SniAsyncCallback callback = _pendingWriteCallback;
            _pendingWriteCallback = null;
            callback(this, status);
        }

        private void OnWriteCompleted()
        {
            ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter = _writeAwaiter;
            SniAsyncCallback callback = _pendingWriteCallback;
            SniProviders provider = _asyncProvider;
            _writeAwaiter = default;
            _pendingWriteCallback = null;
            _queuedError = null;

            uint status = TdsEnums.SNI_SUCCESS;
            try
            {
                awaiter.GetResult();
#if DEBUG
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.INFO, "Connection Id {0}, Packet Id {1} _dataLength {2} written to stream.", args0: _owner?.ConnectionId, args1: _id, args2: _dataLength);
#endif
            }
            catch (Exception e)
            {
                SniLoadHandle.LastError = new SniError(provider, SniCommon.InternalExceptionError, e);
#if DEBUG
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPacket), EventType.ERR, "Connection Id {0}, Internal Exception occurred while writing data: {1}", args0: _owner?.ConnectionId, args1: e?.Message);
#endif
                status = TdsEnums.SNI_ERROR;
            }
            callback(this, status);
        }
    }
}

#endif
