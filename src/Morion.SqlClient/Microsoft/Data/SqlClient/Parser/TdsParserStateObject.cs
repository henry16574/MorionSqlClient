// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Utilities;


namespace Microsoft.Data.SqlClient.Parser
{
    internal abstract partial class TdsParserStateObject
    {
        private static readonly ContextCallback s_readAsyncCallbackComplete = ReadAsyncCallbackComplete;

        private static int s_objectTypeCount; // EventSource counter
        internal readonly int _objectID = Interlocked.Increment(ref s_objectTypeCount);

        [Flags]
        internal enum SnapshottedStateFlags : byte
        {
            None = 0,
            PendingData = 1 << 1,
            OpenResult = 1 << 2,
            ErrorTokenReceived = 1 << 3,  // Keep track of whether an error was received for the result. This is reset upon each done token
            ColMetaDataReceived = 1 << 4, // Used to keep track of when to fire StatementCompleted event.
            AttentionReceived = 1 << 5    // NOTE: Received is not volatile as it is only ever accessed\modified by TryRun its callees (i.e. single threaded access)
        }

        internal readonly struct SniErrorDetails
        {
            public readonly string ErrorMessage;
            public readonly int NativeError;
            public readonly uint SniErrorNumber;
            public readonly int Provider;
            public readonly uint LineNumber;
            public readonly string Function;
            public readonly Exception Exception;

            internal SniErrorDetails(string errorMessage, int nativeError, uint sniErrorNumber, int provider, uint lineNumber, string function, Exception exception = null)
            {
                ErrorMessage = errorMessage;
                NativeError = nativeError;
                SniErrorNumber = sniErrorNumber;
                Provider = provider;
                LineNumber = lineNumber;
                Function = function;
                Exception = exception;
            }
        }

        private static class TimeoutState
        {
            public const int Stopped = 0;
            public const int Running = 1;
            public const int ExpiredAsync = 2;
            public const int ExpiredSync = 3;
        }

        private enum SnapshotStatus
        {
            NotActive,
            ReplayStarting,
            ReplayRunning,
            ContinueRunning
        }

        private const int AttentionTimeoutSeconds = 5;

        // Ticks to consider a connection "good" after a successful I/O (10,000 ticks = 1 ms)
        // The resolution of the timer is typically in the range 10 to 16 milliseconds according to msdn.
        // We choose a value that is smaller than the likely timer resolution, but
        // large enough to ensure that check connection execution will be 0.1% or less
        // of very small open, query, close loops.
        private const long CheckConnectionWindow = 50000;

        protected readonly TdsParser _parser;                            // TdsParser pointer
        private readonly WeakReference<object> _owner = new(null);   // the owner of this session, used to track when it's been orphaned
        internal SqlDataReader.SharedState _readerState;                    // susbset of SqlDataReader state (if it is the owner) necessary for parsing abandoned results in TDS
        private int _activateCount;                     // 0 when we're in the pool, 1 when we're not, all others are an error
        private SnapshottedStateFlags _snapshottedState;

        // Two buffers exist in tdsparser, an in buffer and an out buffer.  For the out buffer, only
        // one bookkeeping variable is needed, the number of bytes used in the buffer.  For the in buffer,
        // three variables are actually needed.  First, we need to record from the netlib how many bytes it
        // read from the netlib, this variable is _inBytesRead.  Then, we need to also keep track of how many
        // bytes we have used as we consume the bytes from the buffer, that variable is _inBytesUsed.  Third,
        // we need to keep track of how many bytes are left in the packet, so that we know when we have reached
        // the end of the packet and so we need to consume the next header.  That variable is _inBytesPacket.

        // Header length constants
        internal readonly int _inputHeaderLen = TdsEnums.HEADER_LEN;
        internal readonly int _outputHeaderLen = TdsEnums.HEADER_LEN;

        // Out buffer variables
        internal byte[] _outBuff;                         // internal write buffer - initialize on login
        internal int _outBytesUsed = TdsEnums.HEADER_LEN; // number of bytes used in internal write buffer - initialize past header

        // In buffer variables

        /// <summary>
        /// internal read buffer - initialize on login
        /// </summary>
        protected byte[] _inBuff;
        /// <summary>
        /// number of bytes used in internal read buffer
        /// </summary>
        internal int _inBytesUsed;
        /// <summary>
        /// number of bytes read into internal read buffer
        /// </summary>
        internal int _inBytesRead;

        /// <summary>
        /// number of bytes left in packet
        /// </summary>
        internal int _inBytesPacket;
        private int _bufferEpoch;

        private int _packetSize;
        private const int MaxSpareInBuffers = 4;
        private byte[][] _spareInBuffers;
        private int _spareInBufferCount;
        private Packet _sparePacket0;
        private Packet _sparePacket1;

        private const int MaxSpareOutBuffers = 8;
        private ObjectPool<byte[]> _spareOutBuffers;
        private int _spareOutBufferSize;
        private bool _spareBuffersDisposed;

        internal int _spid;                                 // SPID of the current connection

        // Packet state variables
        internal byte _outputMessageType;                   // tds header type
        internal byte _messageStatus;                       // tds header status
        internal byte _outputPacketNumber = 1;              // number of packets sent to server in message - start at 1 per ramas
        internal uint _outputPacketCount;

        internal volatile bool _fResetEventOwned;           // ResetEvent serializing call to sp_reset_connection
        internal volatile bool _fResetConnectionSent;       // For multiple packet execute
        internal bool _bulkCopyOpperationInProgress;        // Set to true during bulk copy and used to turn toggle write timeouts.
        internal bool _bulkCopyWriteTimeout;                // Set to trun when _bulkCopyOperationInProgress is trun and write timeout happens

        // SNI variables
        /// <summary>
        /// Synchronizes state object cancellation, close, and packet flush operations.
        /// </summary>
        internal readonly Lock SyncLock = new();

        /// <summary>
        /// Used to synchronize access to _writePacketCache and _pendingWritePackets
        /// </summary>
        protected readonly Lock _writePacketLockObject = new();

        // Async variables
        private int _pendingCallbacks;                      // we increment this before each async read/write call and decrement it in the callback.  We use this to determine when to release the GcHandle...

        // Timeout variables
        private long _timeoutMilliseconds;
        private long _timeoutTime;                          // variable used for timeout computations, holds the value of the hi-res performance counter at which this request should expire
        private int _timeoutState;                          // expected to be one of the constant values TimeoutStopped, TimeoutRunning, TimeoutExpiredAsync, TimeoutExpiredSync
        private int _timeoutIdentitySource;
        private volatile int _timeoutIdentityValue;
        internal volatile bool _attentionSent;              // true if we sent an Attention to the server
        internal volatile bool _attentionSending;
        private readonly TimerCallback _onTimeoutAsync;
        private readonly WeakReference _cancellationOwner = new WeakReference(null);

        // Below 2 properties are used to enforce timeout delays in code to
        // reproduce issues related to threadpool starvation and timeout delay.
        // It should always be set to false by default, and only be enabled during testing.
        internal bool _enforceTimeoutDelay = false;
        internal int _enforcedTimeoutDelayInMilliSeconds = 5000;

        private readonly LastIOTimer _lastSuccessfulIOTimer;

        // secure password information to be stored
        //  At maximum number of secure string that need to be stored is two; one for login password and the other for new change password
        private readonly SecureString[] _securePasswords = new SecureString[2] { null, null };
        private readonly int[] _securePasswordOffsetsInBuffer = new int[2];

        // This variable is used to track whether another thread has requested a cancel.  The
        // synchronization points are
        //   On the user's execute thread:
        //     1) the first packet write
        //     2) session close - return this stateObj to the session pool
        //   On cancel thread we only have the cancel call.
        // Currently all access to this variable is inside a lock, The state diagram is:
        // 1) pre first packet write, if cancel is requested, set variable so exception is triggered
        //    on user thread when first packet write is attempted
        // 2) post first packet write, but before session return - a call to cancel will send an
        //    attention to the server
        // 3) post session close - no attention is allowed
        private bool _cancelled;
        private const int WaitForCancellationLockPollTimeout = 100;

        // Cache the transaction for which this command was executed so upon completion we can
        // decrement the appropriate result count.
        internal SqlInternalTransaction _executedUnderTransaction;

        // TDS stream processing variables
        internal ulong _longlen;                                     // plp data length indicator
        internal ulong _longlenleft;                                 // Length of data left to read (64 bit lengths)
        // Scratch buffer for primitive reads; variable-length operations grow it as needed.
        internal byte[] _bTmp = new byte[sizeof(long)];
        internal int _bTmpRead;                   // Counter for number of temporary bytes read
        internal Decoder _plpdecoder;             // Decoder object to process plp character data
        internal int _plpPendingChar = -1;        // Carry char when decoding 4-byte UTF-8 PLP scalar into 1-char space
        internal byte[] _plpLeftOverBytes;        // Unconsumed PLP bytes after bounded Decoder.Convert
        internal int _plpLeftOverOffset;
        internal int _plpLeftOverCount;
        internal char[] _plpCharScratch;

        internal bool HasPlpPendingCharsOrBytes => _plpPendingChar >= 0 || _plpLeftOverCount > 0;

        internal void ResetPlpDecoderState()
        {
            _plpdecoder = null;
            _plpPendingChar = -1;
            _plpLeftOverOffset = 0;
            _plpLeftOverCount = 0;
        }
        internal bool _accumulateInfoEvents;               // TRUE - accumulate info messages during TdsParser.Run, FALSE - fire them
        internal List<SqlError> _pendingInfoEvents;
        internal byte[] _bLongBytes;                 // scratch buffer to serialize Long values (8 bytes).
        internal byte[] _bIntBytes;                 // scratch buffer to serialize Int values (4 bytes).
        internal byte[] _bShortBytes;                 // scratch buffer to serialize Short values (2 bytes).
        internal byte[] _bDecimalBytes;                 // scratch buffer to serialize decimal values (17 bytes).

        // DO NOT USE THIS BUFFER FOR OTHER THINGS.
        // ProcessHeader can be called ANYTIME while doing network reads.
        private readonly byte[] _partialHeaderBuffer = new byte[TdsEnums.HEADER_LEN];   // Scratch buffer for ProcessHeader
        internal int _partialHeaderBytesRead;

        internal TdsColumnMetadataToken _cleanupMetaData;
        internal TdsAltMetadataCollection _cleanupAltMetaDataSetArray;

        private SniContext _sniContext = SniContext.Undefined;
#if DEBUG
        private SniContext _debugOnlyCopyOfSniContext = SniContext.Undefined;
#endif

        private bool _bcpLock;

        // Null bitmap compression (NBC) information for the current row
        private NullBitmap _nullBitmapInfo;

        // Async
        internal TaskCompletionSource<object> _networkPacketTaskSource;
        private ISniReadCompletion _readCompletion;
        private long _readCompletionGeneration;
        internal ISniReadCompletion _directReadCompletion;
        internal bool _directReadCompletedSync;
        internal SqlDataReader.SharedState _ownedReaderState;
        internal ISniReadCompletion CurrentReadCompletion => Volatile.Read(ref _readCompletion);
        internal void ClearReadCompletion() => Volatile.Write(ref _readCompletion, null);
        internal void FailPendingReadCompletion(Exception exception)
        {
            ISniReadCompletion completion = Interlocked.Exchange(ref _readCompletion, null);
            completion?.OnReadFaulted(exception);
        }
        private Timer _networkPacketTimeout;
        private readonly Lock _timeoutSync = new();
        private bool _timerArmed;
        private long _armedDueTicks; // 0 means disarmed (Timeout.Infinite)
        private bool _timeoutDisposed;
        internal bool _syncOverAsync = true;
        internal bool IsSnapshotActive => _snapshotStatus != SnapshotStatus.NotActive;
        internal bool CanAdvanceSnapshot(bool allowSamePacket = false) =>
            _snapshot != null &&
            _bTmpRead == 0 &&
            _partialHeaderBytesRead == 0 &&
            _inBytesRead >= TdsEnums.HEADER_LEN &&
            (_snapshotStatus == SnapshotStatus.NotActive
                ? (allowSamePacket && _snapshot.HasNoStorage)
                : _snapshot.CanAdvanceToCurrentPacketCore(allowSamePacket));
        private SnapshotStatus _snapshotStatus;
        private StateSnapshot _snapshot;
        private StateSnapshot _cachedSnapshot;
        internal ExecutionContext _executionContext;
        internal bool _asyncReadWithoutSnapshot;
#if DEBUG
        // Used to override the assert than ensures that the stacktraces on subsequent replays are the same
        // This is useful is you are purposefully running the replay from a different thread (e.g. during SqlDataReader.Close)
        internal bool _permitReplayStackTraceToDiffer;

        // Used to indicate that the higher level object believes that this stateObj has enough data to complete an operation
        // If this stateObj has to read, then it will raise an assert
        internal bool _shouldHaveEnoughData;
#endif

        // local exceptions to cache warnings and errors
        internal SqlErrorCollection _errors;
        internal SqlErrorCollection _warnings;
        internal readonly Lock _errorAndWarningsLock = new();
        private volatile bool _hasErrorOrWarning;

        // local exceptions to cache warnings and errors that occurred prior to sending attention
        internal SqlErrorCollection _preAttentionErrors;
        internal SqlErrorCollection _preAttentionWarnings;

        private volatile TaskCompletionSource<object> _writeCompletionSource;
        private readonly TdsAsyncWriteCompletion _writeCompletion = new();
        private readonly TdsAsyncReadCompletion _readAwaiter = new();
        protected volatile int _asyncWriteCount;
        private volatile Exception _delayedWriteAsyncCallbackException; // set by write async callback if completion source is not yet created

        // _readingcount is incremented when we are about to read.
        // We check the parser state afterwards.
        // When the read is completed, we decrement it before handling errors
        // as the error handling may end up calling Dispose.
        private int _readingCount;


        // Test hooks
#if DEBUG
        // This is a test hook to enable testing of the retry paths.
        // When set to true, almost every possible retry point will be attempted.
        // This will drastically impact performance.
        internal static bool s_forceAllPends = false;

        // set this while making a call that should not block.
        // instead of blocking it will fail.
        internal static bool s_failAsyncPends = false;

        // If this is set and an async read is made, then
        // we will switch to syncOverAsync mode for the
        // remainder of the async operation.
        internal static bool s_forceSyncOverAsyncAfterFirstPend = false;

        // Requests to send attention will be ignored when s_skipSendAttention is true.
        // This is useful to simulate circumstances where timeouts do not recover.
        internal static bool s_skipSendAttention = false;

        // Prevents any pending read from completing until the user signals it using
        // CompletePendingReadWithSuccess() or CompletePendingReadWithFailure(int errorCode) in SqlCommand\SqlDataReader
        internal static bool s_forcePendingReadsToWaitForUser = false;
        internal TaskCompletionSource<object> _realNetworkPacketTaskSource;

        // Field is never assigned to, and will always have its default value
#pragma warning disable 0649
        // Set to true to enable checking the call stacks match when packet retry occurs.
        internal static bool s_checkNetworkPacketRetryStacks = false;
#pragma warning restore 0649
#endif

        //////////////////
        // Constructors //
        //////////////////

        protected TdsParserStateObject(TdsParser parser)
        {
            // Construct a physical connection
            Debug.Assert(parser != null, "no parser?");
            _parser = parser;
            _onTimeoutAsync = OnTimeoutAsync;

            // For physical connection, initialize to default login packet size.
            SetPacketSize(TdsEnums.DEFAULT_LOGIN_PACKET_SIZE);

            // we post a callback that represents the call to dispose; once the
            // object is disposed, the next callback will cause the GC Handle to
            // be released.
            IncrementPendingCallbacks();
            _lastSuccessfulIOTimer = new LastIOTimer();
        }

        protected TdsParserStateObject(TdsParser parser, TdsParserStateObject physicalConnection, bool async)
        {
            // Construct a MARS session
            Debug.Assert(parser != null, "no parser?");
            _parser = parser;
            _onTimeoutAsync = OnTimeoutAsync;
            SniContext = SniContext.Snix_GetMarsSession;

            Debug.Assert(_parser._physicalStateObj != null, "no physical session?");
            Debug.Assert(_parser._physicalStateObj._inBuff != null, "no in buffer?");
            Debug.Assert(_parser._physicalStateObj._outBuff != null, "no out buffer?");
            Debug.Assert(_parser._physicalStateObj._outBuff.Length ==
                         _parser._physicalStateObj._packetSize, "Unexpected unequal buffers.");

            // Determine packet size based on physical connection packet size.
            SetPacketSize(_parser._physicalStateObj._packetSize);

            CreateSessionHandle(physicalConnection, async);

            if (IsFailedHandle())
            {
                AddError(parser.ProcessSNIError(this));
                ThrowExceptionAndWarning();
            }

            // we post a callback that represents the call to dispose; once the
            // object is disposed, the next callback will cause the GC Handle to
            // be released.
            IncrementPendingCallbacks();
            _lastSuccessfulIOTimer = parser._physicalStateObj._lastSuccessfulIOTimer;
        }

        private void SetSnapshottedState(SnapshottedStateFlags flag, bool value)
        {
            if (value)
            {
                _snapshottedState |= flag;
            }
            else
            {
                _snapshottedState &= ~flag;
            }
        }

        private bool GetSnapshottedState(SnapshottedStateFlags flag)
        {
            return (_snapshottedState & flag) == flag;
        }

        ////////////////
        // Properties //
        ////////////////

        internal bool HasOpenResult
        {
            get => GetSnapshottedState(SnapshottedStateFlags.OpenResult);
            set => SetSnapshottedState(SnapshottedStateFlags.OpenResult, value);
        }

        internal bool HasPendingData
        {
            get => GetSnapshottedState(SnapshottedStateFlags.PendingData);
            set => SetSnapshottedState(SnapshottedStateFlags.PendingData, value);
        }

        internal bool HasReceivedError
        {
            get => GetSnapshottedState(SnapshottedStateFlags.ErrorTokenReceived);
            set => SetSnapshottedState(SnapshottedStateFlags.ErrorTokenReceived, value);
        }

        internal bool HasReceivedAttention
        {
            get => GetSnapshottedState(SnapshottedStateFlags.AttentionReceived);
            set => SetSnapshottedState(SnapshottedStateFlags.AttentionReceived, value);
        }

        internal bool HasReceivedColumnMetadata
        {
            get => GetSnapshottedState(SnapshottedStateFlags.ColMetaDataReceived);
            set => SetSnapshottedState(SnapshottedStateFlags.ColMetaDataReceived, value);
        }

        internal int ObjectID => _objectID;

        // BcpLock - use to lock this object if there is a potential risk of using this object
        // between tds packets
        internal bool BcpLock
        {
            get => _bcpLock;
            set => _bcpLock = value;
        }

#if DEBUG
        internal SniContext DebugOnlyCopyOfSniContext => _debugOnlyCopyOfSniContext;

        internal void InvalidateDebugOnlyCopyOfSniContext()
        {
            _debugOnlyCopyOfSniContext = SniContext.Undefined;
        }
#endif

        internal bool IsOrphaned
        {
            get
            {
                bool isAlive = _owner.TryGetTarget(out object target);
                Debug.Assert((0 == _activateCount && !isAlive) // in pool
                             || (1 == _activateCount && isAlive && target != null)
                             || (1 == _activateCount && !isAlive), "Unknown state on TdsParserStateObject.IsOrphaned!");
                return (0 != _activateCount && !isAlive);
            }
        }

        internal object Owner
        {
            set
            {
                Debug.Assert(value == null || !_owner.TryGetTarget(out object target) || value is SqlDataReader reader1 && reader1.Command == target, "Should not be changing the owner of an owned stateObj");
                if (value is SqlDataReader reader)
                {
                    _readerState = reader._sharedState;
                }
                else
                {
                    _readerState = null;
                }
                _owner.SetTarget(value);
            }
        }

        internal bool HasOwner => _owner.TryGetTarget(out _);

        internal TdsParser Parser => _parser;

        internal SniContext SniContext
        {
            get
            {
                return _sniContext;
            }
            set
            {
                _sniContext = value;
#if DEBUG
                _debugOnlyCopyOfSniContext = value;
#endif
            }
        }

        internal bool TimeoutHasExpired
        {
            get
            {
                Debug.Assert(0 == Volatile.Read(ref _timeoutMilliseconds) || 0 == Volatile.Read(ref _timeoutTime), "_timeoutTime hasn't been reset");
                return TdsParserStaticMethods.TimeoutHasExpired(Volatile.Read(ref _timeoutTime));
            }
        }

        internal long TimeoutTime
        {
            get
            {
                long timeoutMilliseconds = Interlocked.Exchange(ref _timeoutMilliseconds, 0);
                if (0 != timeoutMilliseconds)
                {
                    Volatile.Write(ref _timeoutTime, TdsParserStaticMethods.GetTimeout(timeoutMilliseconds));
                }
                return Volatile.Read(ref _timeoutTime);
            }
            set
            {
                Volatile.Write(ref _timeoutMilliseconds, 0);
                Volatile.Write(ref _timeoutTime, value);
            }
        }

        ////////////////
        // Properties //
        ////////////////

        internal abstract uint Status { get; }

        internal abstract Guid? SessionId { get; }

        internal abstract SessionHandle SessionHandle { get; }

        protected abstract PacketHandle EmptyReadPacket { get; }

        protected abstract void CreateSessionHandle(TdsParserStateObject physicalConnection, bool async);

        internal abstract void AssignPendingDNSInfo(string userProtocol, string DNSCacheKey, ref SQLDNSInfo pendingDNSInfo);

        internal abstract void CreatePhysicalSNIHandle(
            string serverName,
            TimeoutTimer timeout,
            out byte[] instanceName,
            out ResolvedServerSpn resolvedSpn,
            bool flushCache,
            bool async,
            bool fParallel,
            TransparentNetworkResolutionState transparentNetworkResolutionState,
            int totalTimeout,
            SqlConnectionIPAddressPreference iPAddressPreference,
            string cachedFQDN,
            ref SQLDNSInfo pendingDNSInfo,
            string serverSPN,
            bool isIntegratedSecurity,
            bool tlsFirst,
            string hostNameInCertificate,
            string serverCertificateFilename);

        /// <summary>
        /// Performs the TLS handshake on the physical connection.
        /// </summary>
        internal abstract uint EnableSsl(ref uint info, bool tlsFirst, string serverCertificateFilename, Connection.EncryptionInfoAccumulator encryptionInfo);

        internal abstract uint CheckConnection();

        internal abstract PacketHandle GetResetWritePacket(int dataSize);

        internal abstract PacketHandle CreateAndSetAttentionPacket();

        protected abstract uint SniPacketGetData(PacketHandle packet, byte[] _inBuff, ref uint dataSize);

        internal abstract void SetPacketData(PacketHandle packet, byte[] buffer, int bytesUsed);

        internal virtual void SetPacketClearOnRelease(PacketHandle packet) { }

        protected abstract bool CheckPacket(PacketHandle packet, TaskCompletionSource<object> source);

        internal abstract void Dispose();

        protected abstract void FreeGcHandle(int remaining, bool release);

        internal abstract bool IsFailedHandle();

        internal abstract bool IsPacketEmpty(PacketHandle readPacket);

        internal abstract void ReleasePacket(PacketHandle syncReadPacket);

        internal abstract PacketHandle ReadSyncOverAsync(int timeoutRemaining, out uint error);

        internal abstract uint WritePacket(PacketHandle packet, bool sync);

        internal virtual bool SupportsDirectIo => false;

        internal virtual uint ReadSyncOverAsyncDirect(Span<byte> destination, int timeoutRemaining, out int bytesRead) =>
            throw new NotSupportedException();

        internal virtual uint ReadAsyncDirect(SessionHandle handle, byte[] destination, out int bytesRead) =>
            throw new NotSupportedException();

        internal virtual uint WritePacketDirect(ReadOnlySpan<byte> data) =>
            throw new NotSupportedException();

        internal virtual uint WritePacketAsyncDirect(byte[] buffer, int length) =>
            throw new NotSupportedException();

        internal abstract PacketHandle AddPacketToPendingList(PacketHandle packet);

        protected abstract void RemovePacketFromPendingList(PacketHandle pointer);

        internal abstract void ClearAllWritePackets();

        internal abstract bool IsValidPacket(PacketHandle packetPointer);

        internal abstract PacketHandle ReadAsync(SessionHandle handle, out uint error);

        internal abstract uint SniGetConnectionId(ref Guid clientConnectionId);

        internal abstract uint WaitForSSLHandShakeToComplete(out SslProtocols protocolVersion);

        internal abstract uint DisableSsl();

        internal abstract SspiContextProvider CreateSspiContextProvider();

        internal abstract uint EnableMars(ref uint info);

        internal abstract uint PostReadAsyncForMars(TdsParserStateObject physicalStateObject);

        internal abstract uint SetConnectionBufferSize(ref uint unsignedPacketSize);

        internal abstract void DisposePacketCache();

        internal abstract SniErrorDetails GetErrorDetails();

        internal int GetTimeoutRemaining()
        {
            long timeoutMilliseconds = Interlocked.Exchange(ref _timeoutMilliseconds, 0);
            if (0 != timeoutMilliseconds)
            {
                int remaining = (int)Math.Min((long)int.MaxValue, timeoutMilliseconds);
                Volatile.Write(ref _timeoutTime, TdsParserStaticMethods.GetTimeout(timeoutMilliseconds));
                return remaining;
            }
            else
            {
                return TdsParserStaticMethods.GetTimeoutMilliseconds(Volatile.Read(ref _timeoutTime));
            }
        }

        internal TdsOperationStatus TryStartNewRow(bool isNullCompressed, int nullBitmapColumnsCount = 0)
        {
            Debug.Assert(!isNullCompressed || nullBitmapColumnsCount > 0, "Null-Compressed row requires columns count");

            _snapshot?.CloneNullBitmapInfo();

            // initialize or unset null bitmap information for the current row
            if (isNullCompressed)
            {
                TdsOperationStatus result = _nullBitmapInfo.TryInitialize(this, nullBitmapColumnsCount);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }
            else
            {
                _nullBitmapInfo.Clean();
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadChars(char[] chars, int charsOffset, int charsCount, out int charsCopied)
        {
            charsCopied = 0;
            while (charsCopied < charsCount)
            {
                // check if the current buffer contains some bytes we need to copy and copy them
                //  in a block
                int bytesToRead = Math.Min(
                    (charsCount - charsCopied) * 2,
                    unchecked((_inBytesRead - _inBytesUsed) & (int)0xFFFFFFFE) // it the result is odd take off the 0 to make it even
                );
                if (bytesToRead > 0)
                {
                    Buffer.BlockCopy(
                        _inBuff,
                        _inBytesUsed,
                        chars,
                        (charsOffset + charsCopied) * 2, // offset in bytes,
                        bytesToRead
                    );
                    charsCopied += (bytesToRead / 2);
                    _inBytesUsed += bytesToRead;
                    _inBytesPacket -= bytesToRead;
                }

                // if the number of chars requested is lower than the number copied then we need
                //  to request a new packet, use TryReadChar() to do this then loop back to see
                //  if we can copy another bulk of chars from the new buffer

                if (charsCopied < charsCount)
                {
                    TdsOperationStatus result = TryReadChar(out chars[charsOffset + charsCopied]);
                    if (result == TdsOperationStatus.Done)
                    {
                        charsCopied += 1;
                    }
                    else
                    {
                        return result;
                    }
                }
            }
            if (!BitConverter.IsLittleEndian)
            {
                for (int ii = charsOffset; ii < charsCopied + charsOffset; ii++)
                {
                    chars[ii] = (char)BinaryPrimitives.ReverseEndianness((ushort)chars[ii]);
                }
            }
            return TdsOperationStatus.Done;
        }

        internal bool IsRowTokenReady()
        {
            // Removing one byte since TryReadByteArray\TryReadByte will aggressively read the next packet if there is no data left - so we need to ensure there is a spare byte
            int bytesRemaining = Math.Min(_inBytesPacket, _inBytesRead - _inBytesUsed) - 1;

            if (bytesRemaining > 0)
            {
                if (_inBuff[_inBytesUsed] == TdsEnums.SQLROW)
                {
                    // At a row token, so we're ready
                    return true;
                }
                else if (_inBuff[_inBytesUsed] == TdsEnums.SQLNBCROW)
                {
                    // NBC row token, ensure that we have enough data for the bitmap
                    // SQLNBCROW + Null Bitmap (copied from NullBitmap.TryInitialize)
                    int bytesToRead = 1 + (_cleanupMetaData.Length + 7) / 8;
                    return (bytesToRead <= bytesRemaining);
                }
            }

            // No data left, or not at a row token
            return false;
        }

        internal bool IsNullCompressionBitSet(int columnOrdinal)
        {
            return _nullBitmapInfo.IsGuaranteedNull(columnOrdinal);
        }
    }
}
