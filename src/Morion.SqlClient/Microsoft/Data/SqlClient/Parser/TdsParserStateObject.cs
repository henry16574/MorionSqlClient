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

        private struct NullBitmap
        {
            private byte[] _nullBitmap;
            private int _columnsCount; // set to 0 if not used or > 0 for NBC rows

            internal TdsOperationStatus TryInitialize(TdsParserStateObject stateObj, int columnsCount)
            {
                _columnsCount = columnsCount;
                // 1-8 columns need 1 byte
                // 9-16: 2 bytes, and so on
                int bitmapArrayLength = (columnsCount + 7) / 8;

                // allow reuse of previously allocated bitmap
                if (_nullBitmap == null || _nullBitmap.Length < bitmapArrayLength)
                {
                    _nullBitmap = new byte[bitmapArrayLength];
                }

                // read the null bitmap compression information from TDS
                TdsOperationStatus result = stateObj.TryReadByteArray(_nullBitmap.AsSpan(0, bitmapArrayLength), bitmapArrayLength);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                SqlClientEventSource.Log.TryAdvancedTraceEvent("TdsParserStateObject.NullBitmap.Initialize | INFO | ADV | State Object Id {0}, NBCROW bitmap received, column count = {1}", stateObj.ObjectID, columnsCount);
                SqlClientEventSource.Log.TryAdvancedTraceBinEvent("TdsParserStateObject.NullBitmap.Initialize | INFO | ADV | State Object Id {0}, NBCROW bitmap data. Null Bitmap: {1}, Null bitmap length: {2}", stateObj.ObjectID, _nullBitmap, bitmapArrayLength);

                return TdsOperationStatus.Done;
            }

            internal bool ReferenceEquals(NullBitmap obj)
            {
                return object.ReferenceEquals(_nullBitmap, obj._nullBitmap);
            }

            internal NullBitmap Clone()
            {
                NullBitmap newBitmap = new NullBitmap();
                newBitmap._nullBitmap = _nullBitmap == null ? null : (byte[])_nullBitmap.Clone();
                newBitmap._columnsCount = _columnsCount;
                return newBitmap;
            }

            internal void Clean()
            {
                _columnsCount = 0;
                // no need to free _nullBitmap array - it is cached for the next row
            }

            /// <summary>
            /// If this method returns true, the value is guaranteed to be null. This is not true vice versa:
            /// if the bitmap value is false (if this method returns false), the value can be either null or non-null - no guarantee in this case.
            /// To determine whether it is null or not, read it from the TDS (per NBCROW design spec, for IMAGE/TEXT/NTEXT columns server might send
            /// bitmap = 0, when the actual value is null).
            /// </summary>
            internal bool IsGuaranteedNull(int columnOrdinal)
            {
                if (_columnsCount == 0)
                {
                    // not an NBC row
                    return false;
                }

                Debug.Assert(columnOrdinal >= 0 && columnOrdinal < _columnsCount, "Invalid column ordinal");

                byte testBit = (byte)(1 << (columnOrdinal & 0x7)); // columnOrdinal & 0x7 == columnOrdinal MOD 0x7
                byte testByte = _nullBitmap[columnOrdinal >> 3];
                return (testBit & testByte) != 0;
            }
        }


        /////////////////////
        // General methods //
        /////////////////////

        // If this object is part of a TdsParserSessionPool, then this *must* be called inside the pool's lock
        internal void Activate(object owner)
        {
            Debug.Assert(_parser.MARSOn, "Can not activate a non-MARS connection");
            Owner = owner; // must assign an owner for reclamation to work
            int result = Interlocked.Increment(ref _activateCount);   // must have non-zero activation count for reclamation to work too.
            Debug.Assert(result == 1, "invalid deactivate count");
        }

        // This method is only called by the command or datareader as a result of a user initiated
        // cancel request.
        internal void Cancel(object caller)
        {
            Debug.Assert(caller != null, "Null caller for Cancel!");
            Debug.Assert(caller is SqlCommand || caller is SqlDataReader, "Calling API with invalid caller type: " + caller.GetType());

            bool hasLock = false;
            try
            {
                // Keep looping until we either grabbed the lock (and therefore sent attention) or the connection closes\breaks
                while ((!hasLock) && (_parser.State != TdsParserState.Closed) && (_parser.State != TdsParserState.Broken))
                {
                    hasLock = SyncLock.TryEnter(WaitForCancellationLockPollTimeout);
                    if (hasLock)
                    { // Lock for the time being - since we need to synchronize the attention send.
                      // This lock is also protecting against concurrent close and async continuations

                        // Ensure that, once we have the lock, that we are still the owner
                        if ((!_cancelled) && (_cancellationOwner.Target == caller))
                        {
                            _cancelled = true;

                            if (HasPendingData && !_attentionSent)
                            {
                                bool hasParserLock = false;
                                // Keep looping until we have the parser lock (and so are allowed to write), or the connection closes\breaks
                                while ((!hasParserLock) && (_parser.State != TdsParserState.Closed) && (_parser.State != TdsParserState.Broken))
                                {
                                    try
                                    {
                                        _parser.Connection._parserLock.Wait(canReleaseFromAnyThread: false, timeout: WaitForCancellationLockPollTimeout, lockTaken: ref hasParserLock);
                                        if (hasParserLock)
                                        {
                                            _parser.Connection.ThreadHasParserLockForClose = true;
                                            SendAttention();
                                        }
                                    }
                                    finally
                                    {
                                        if (hasParserLock)
                                        {
                                            if (_parser.Connection.ThreadHasParserLockForClose)
                                            {
                                                _parser.Connection.ThreadHasParserLockForClose = false;
                                            }
                                            _parser.Connection._parserLock.Release();
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                if (hasLock)
                {
                    SyncLock.Exit();
                }
            }
        }

        private void ResetCancelAndProcessAttention()
        {
            // This method is shared by CloseSession initiated by DataReader.Close or completed
            // command execution, as well as the session reclamation code for cases where the
            // DataReader is opened and then GC'ed.
            lock (SyncLock)
            {
                // Reset cancel state.
                _cancelled = false;
                _cancellationOwner.Target = null;
                ResetPlpDecoderState();

                if (_attentionSent)
                {
                    // Make sure we're cleaning up the AttentionAck if Cancel happened before taking the lock.
                    // We serialize Cancel/CloseSession to prevent a race condition between these two states.
                    // The problem is that both sending and receiving attentions are time taking
                    // operations.
                    Parser.ProcessPendingAck(this);
                }
                SetTimeoutStateStopped();
            }
        }

        // CancelRequest - use to cancel while writing a request to the server
        //
        // o none of the request might have been sent to the server, simply reset the buffer,
        //   sending attention does not hurt
        // o the request was partially written. Send an ignore header to the server. attention is
        //   required if the server was waiting for data (e.g. insert bulk rows)
        // o the request was completely written out and the server started to process the request.
        //   attention is required to have the server stop processing.
        //
        internal void CancelRequest()
        {
            ResetBuffer();    // clear out unsent buffer
            // VSDD#903514, if the first sqlbulkcopy timeout, _outputPacketNumber may not be 1,
            // the next sqlbulkcopy (same connection string) requires this to be 1, hence reset
            // it here when exception happens in the first sqlbulkcopy
            ResetPacketCounters();

            // VSDD#907507, if bulkcopy write timeout happens, it already sent the attention,
            // so no need to send it again
            if (!_bulkCopyWriteTimeout)
            {
                SendAttention();
                Parser.ProcessPendingAck(this);
            }
        }

        /// <summary>
        /// Checks to see if the underlying connection is still valid (used by idle connection resiliency - for active connections)
        /// NOTE: This is not safe to do on a connection that is currently in use
        /// NOTE: This will mark the connection as broken if it is found to be dead
        /// </summary>
        /// <returns>True if the connection is still alive, otherwise false</returns>
        internal bool ValidateSNIConnection()
        {
            if ((_parser == null) || ((_parser.State == TdsParserState.Broken) || (_parser.State == TdsParserState.Closed)))
            {
                return false;
            }

            if (DateTime.UtcNow.Ticks - _lastSuccessfulIOTimer._value <= CheckConnectionWindow)
            {
                return true;
            }

            uint error = TdsEnums.SNI_SUCCESS;
            SniContext = SniContext.Snix_Connect;
            try
            {
                Interlocked.Increment(ref _readingCount);
                error = CheckConnection();
            }
            finally
            {
                Interlocked.Decrement(ref _readingCount);
            }
            return (error == TdsEnums.SNI_SUCCESS) || (error == TdsEnums.SNI_WAIT_TIMEOUT);
        }

        public void CheckSetResetConnectionState(uint error, CallbackType callbackType)
        {
            // Should only be called for MARS - that is the only time we need to take
            // the ResetConnection lock!

            // SQL BU DT 333026 - It was raised in a security review by Microsoft questioning whether
            // we need to actually process the resulting packet (sp_reset ack or error) to know if the
            // reset actually succeeded.  There was a concern that if the reset failed and we proceeded
            // there might be a security issue present.  We have been assured by the server that if
            // sp_reset fails, they guarantee they will kill the resulting connection.  So - it is
            // safe for us to simply receive the packet and then consume the pre-login later.

            Debug.Assert(_parser.MARSOn, "Should not be calling CheckSetResetConnectionState on non MARS connection");

            if (_fResetEventOwned)
            {
                if (callbackType == CallbackType.Read && TdsEnums.SNI_SUCCESS == error)
                {
                    // RESET SUCCEEDED!
                    // If we are on read callback and no error occurred (and we own reset event) -
                    // then we sent the sp_reset_connection and so we need to reset sp_reset_connection
                    // flag to false, and then release the ResetEvent.
                    _parser._fResetConnection = false;
                    _fResetConnectionSent = false;
                    _fResetEventOwned = !_parser._resetConnectionEvent.Set();
                    Debug.Assert(!_fResetEventOwned, "Invalid AutoResetEvent state!");
                }

                if (TdsEnums.SNI_SUCCESS != error)
                {
                    // RESET FAILED!

                    // If write or read failed with reset, we need to clear event but not mark connection
                    // as reset.
                    _fResetConnectionSent = false;
                    _fResetEventOwned = !_parser._resetConnectionEvent.Set();
                    Debug.Assert(!_fResetEventOwned, "Invalid AutoResetEvent state!");
                }
            }
        }

        internal void StartSession(object cancellationOwner)
        {
            _cancellationOwner.Target = cancellationOwner;
        }

        internal void CloseSession()
        {
            ResetCancelAndProcessAttention();
#if DEBUG
            InvalidateDebugOnlyCopyOfSniContext();
#endif
            Parser.PutSession(this);
        }

        internal int IncrementPendingCallbacks()
        {
            int remaining = Interlocked.Increment(ref _pendingCallbacks);
            SqlClientEventSource.Log.TryAdvancedTraceEvent("TdsParserStateObject.IncrementPendingCallbacks | ADV | State Object Id {0}, after incrementing _pendingCallbacks: {1}", _objectID, _pendingCallbacks);
            Debug.Assert(0 < remaining && remaining <= 3, $"_pendingCallbacks values is invalid after incrementing: {remaining}");
            return remaining;
        }

        internal int DecrementPendingCallbacks(bool release)
        {
            int remaining = Interlocked.Decrement(ref _pendingCallbacks);
            SqlClientEventSource.Log.TryAdvancedTraceEvent("TdsParserStateObject.DecrementPendingCallbacks | ADV | State Object Id {0}, after decrementing _pendingCallbacks: {1}", _objectID, _pendingCallbacks);

            FreeGcHandle(remaining, release);

            // NOTE: TdsParserSessionPool may call DecrementPendingCallbacks on a TdsParserStateObject which is already disposed
            // This is not dangerous (since the stateObj is no longer in use), but we need to add a workaround in the assert for it
            Debug.Assert((remaining == -1 && SessionHandle.IsNull) || (0 <= remaining && remaining < 3), $"_pendingCallbacks values is invalid after decrementing: {remaining}");
            return remaining;
        }

        internal bool Deactivate()
        {
            bool goodForReuse = false;

            try
            {
                TdsParserState state = Parser.State;
                if (state != TdsParserState.Broken && state != TdsParserState.Closed)
                {
                    if (HasPendingData)
                    {
                        Parser.DrainData(this); // This may throw - taking us to catch block.c
                    }

                    if (HasOpenResult)
                    { // SQL BU DT 383773 - need to decrement openResultCount for all pending operations.
                        DecrementOpenResultCount();
                    }

                    ResetCancelAndProcessAttention();
                    goodForReuse = true;
                }
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                ADP.TraceExceptionWithoutRethrow(e);
            }
            return goodForReuse;
        }

        // If this object is part of a TdsParserSessionPool, then this *must* be called inside the pool's lock
        internal void RemoveOwner()
        {
            if (_parser.MARSOn)
            {
                // We only care about the activation count for MARS connections
                int result = Interlocked.Decrement(ref _activateCount);   // must have non-zero activation count for reclamation to work too.
                Debug.Assert(result == 0, "invalid deactivate count");
            }
            Owner = null;
        }

        internal void DecrementOpenResultCount()
        {
            if (_executedUnderTransaction == null)
            {
                // If we were not executed under a transaction - decrement the global count
                // on the parser.
                SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.DecrementOpenResultCount | INFO | State Object Id {0}, Processing Attention.", _objectID);
                _parser.DecrementNonTransactedOpenResultCount();
            }
            else
            {
                // If we were executed under a transaction - decrement the count on the transaction.
                _executedUnderTransaction.DecrementAndObtainOpenResultCount();
                _executedUnderTransaction = null;
            }
            HasOpenResult = false;
        }

        internal void DisposeCounters()
        {
            Timer networkPacketTimeout;
            lock (_timeoutSync)
            {
                _timeoutDisposed = true;
                _timerArmed = false;
                _armedDueTicks = 0;
                networkPacketTimeout = _networkPacketTimeout;
                _networkPacketTimeout = null;
            }
            if (networkPacketTimeout != null)
            {
                networkPacketTimeout.Dispose();
            }

            Debug.Assert(Volatile.Read(ref _readingCount) >= 0, "_readingCount is negative");
            if (Volatile.Read(ref _readingCount) > 0)
            {
                // if _reading is true, we need to wait for it to complete
                // if _reading is false, then future read attempts will
                // already see the null _sessionHandle and abort.

                // We block after nulling _sessionHandle but before disposing it
                // to give a chance for a read that has already grabbed the
                // handle to complete.
                SpinWait.SpinUntil(() => Volatile.Read(ref _readingCount) == 0);
            }

            Volatile.Write(ref _spareBuffersDisposed, true);
            Packet partial = Interlocked.Exchange(ref _partialPacket, null);
            if (partial != null)
            {
                ClearIfUnaliased(partial.DetachBufferAndDispose());
            }
            Interlocked.Exchange(ref _sparePacket0, null);
            Interlocked.Exchange(ref _sparePacket1, null);
            ClearSpareInBuffers();
            ClearSpareOutBuffers(0);
        }

        internal int IncrementAndObtainOpenResultCount(SqlInternalTransaction transaction)
        {
            HasOpenResult = true;

            if (transaction == null)
            {
                // If we are not passed a transaction, we are not executing under a transaction
                // and thus we should increment the global connection result count.
                return _parser.IncrementNonTransactedOpenResultCount();
            }
            else
            {
                // If we are passed a transaction, we are executing under a transaction
                // and thus we should increment the transaction's result count.
                _executedUnderTransaction = transaction;
                return transaction.IncrementAndObtainOpenResultCount();
            }
        }

        internal void SetTimeoutSeconds(int timeout)
        {
            SetTimeoutMilliseconds((long)timeout * 1000L);
        }

        internal void SetTimeoutMilliseconds(long timeout)
        {
            if (timeout <= 0)
            {
                // 0 or less (i.e. Timespan.Infinite) == infinite (which is represented by Int64.MaxValue)
                Volatile.Write(ref _timeoutMilliseconds, 0);
                Volatile.Write(ref _timeoutTime, long.MaxValue);
            }
            else
            {
                Volatile.Write(ref _timeoutTime, 0);
                Volatile.Write(ref _timeoutMilliseconds, timeout);
            }
        }

        private void ArmNetworkPacketTimeoutIfPending(int expectedIdentity, int msecsRemaining)
        {
            lock (_timeoutSync)
            {
                if (_timeoutDisposed || _timeoutIdentityValue != expectedIdentity || Volatile.Read(ref _timeoutState) != TimeoutState.Running)
                {
                    return;
                }

                long desiredDueTicks = Volatile.Read(ref _timeoutTime);
                // Sticky timer fast path: if already armed to fire at or before this query's deadline
                // (and not under test-forced delay), avoid global CLR TimerQueue Change().
                if (!_enforceTimeoutDelay && _timerArmed && _armedDueTicks > 0 && desiredDueTicks > 0 && _armedDueTicks <= desiredDueTicks)
                {
                    return;
                }

                _networkPacketTimeout ??= ADP.UnsafeCreateTimer(_onTimeoutAsync, null, Timeout.Infinite, Timeout.Infinite);
                _timerArmed = true;
                _armedDueTicks = desiredDueTicks;
                ChangeNetworkPacketTimeout(msecsRemaining, Timeout.Infinite);
            }
        }

        private void DisarmNetworkPacketTimeout(bool resetIdentity)
        {
            lock (_timeoutSync)
            {
                if (resetIdentity)
                {
                    _timeoutIdentityValue = 0;
                }

                if (_timerArmed)
                {
                    _timerArmed = false;
                    _armedDueTicks = 0;
                    ChangeNetworkPacketTimeout(Timeout.Infinite, Timeout.Infinite);
                }
            }
        }

        internal (bool Armed, long DueTicks) GetStickyTimerStateForTest()
        {
            lock (_timeoutSync)
            {
                return (_timerArmed, _armedDueTicks);
            }
        }

        private void ChangeNetworkPacketTimeout(int dueTime, int period)
        {
            Timer networkPacketTimeout = _networkPacketTimeout;
            if (networkPacketTimeout != null)
            {
                try
                {
                    networkPacketTimeout.Change(dueTime, period);
                }
                catch (ObjectDisposedException)
                {
                    // _networkPacketTimeout is set to null before Disposing, but there is still a slight chance
                    // that object was disposed after we took a copy
                }
            }
        }

        private void ReadAsyncCallbackCaptureExceptionForCompletion(ISniReadCompletion completion)
        {
            Exception captured = null;
            try
            {
                if (_hasErrorOrWarning)
                {
                    ThrowExceptionAndWarning(asyncClose: true);
                }
                else if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    throw ADP.ClosedConnectionError();
                }
            }
            catch (Exception ex)
            {
                captured = ex;
            }

            if (captured != null)
            {
                completion.OnReadFaulted(captured);
            }
            else
            {
                Debug.Assert(_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed || _parser.Connection.IsConnectionDoomed, "Failed to capture exception while the connection was still healthy");
                Task.Factory.StartNew(() =>
                {
                    _parser.State = TdsParserState.Broken;
                    _parser.Connection.BreakConnection();
                    completion.OnReadFaulted(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
                });
            }
        }

        private static void ReadAsyncCallbackCompleteForCompletion(object state)
        {
            ((ISniReadCompletion)state).OnReadCompleted();
        }

        private void ReadAsyncCallbackCaptureException(TaskCompletionSource<object> source)
        {
            bool captureSuccess = false;
            try
            {
                if (_hasErrorOrWarning)
                {
                    // Do the close on another thread, since we don't want to block the callback thread
                    ThrowExceptionAndWarning(asyncClose: true);
                }
                else if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    // Connection was closed by another thread before we parsed the packet, so no error was added to the collection
                    throw ADP.ClosedConnectionError();
                }
            }
            catch (Exception ex)
            {
                if (source.TrySetException(ex))
                {
                    // There was an exception, and it was successfully stored in the task
                    captureSuccess = true;
                }
            }

            if (!captureSuccess)
            {
                // Either there was no exception, or the task was already completed
                // This is unusual, but possible if a fatal timeout occurred on another thread (which should mean that the connection is now broken)
                Debug.Assert(_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed || _parser.Connection.IsConnectionDoomed, "Failed to capture exception while the connection was still healthy");

                // The safest thing to do is to ensure that the connection is broken and attempt to cancel the task
                // This must be done from another thread to not block the callback thread
                Task.Factory.StartNew(() =>
                {
                    _parser.State = TdsParserState.Broken;
                    _parser.Connection.BreakConnection();
                    source.TrySetCanceled();
                });
            }
        }

        internal void ThrowExceptionAndWarning(bool callerHasConnectionLock = false, bool asyncClose = false)
        {
            _parser.ThrowExceptionAndWarning(this, null, callerHasConnectionLock, asyncClose);
        }

        ////////////////////////////////////////////
        // TDS Packet/buffer manipulation methods //
        ////////////////////////////////////////////

        internal Task ExecuteFlush()
        {
            lock (SyncLock)
            {
                // Only abandon the request locally if none of it was sent. Use the non-wrapping
                // packet count, because the one-byte packet number is 1 again after 256 packets.
                if (_cancelled && _outputPacketCount == 0)
                {
                    ResetBuffer();
                    _cancelled = false;
                    throw SQL.OperationCancelled();
                }
                else
                {
                    Task writePacketTask = WritePacket(TdsEnums.HARDFLUSH);
                    if (writePacketTask == null)
                    {
                        HasPendingData = true;
                        _messageStatus = 0;
                        return null;
                    }
                    else
                    {
                        return AsyncHelper.CreateContinuationTaskWithState(
                            taskToContinue: writePacketTask,
                            state: this,
                            onSuccess: static state =>
                            {
                                state.HasPendingData = true;
                                state._messageStatus = 0;
                            }
                        );
                    }
                }
            }
        }

        // Processes the tds header that is present in the buffer
        internal TdsOperationStatus TryProcessHeader()
        {
            Debug.Assert(_inBytesPacket == 0, "there should not be any bytes left in packet when ReadHeader is called");

            // if the header splits buffer reads - special case!
            if ((_partialHeaderBytesRead > 0) || (_inBytesUsed + _inputHeaderLen > _inBytesRead))
            {
                // VSTS 219884: when some kind of MITM (man-in-the-middle) tool splits the network packets, the message header can be split over
                // several network packets.
                // Note: cannot use ReadByteArray here since it uses _inBytesPacket which is not set yet.
                do
                {
                    int copy = Math.Min(_inBytesRead - _inBytesUsed, _inputHeaderLen - _partialHeaderBytesRead);
                    Debug.Assert(copy > 0, "ReadNetworkPacket read empty buffer");

                    Buffer.BlockCopy(_inBuff, _inBytesUsed, _partialHeaderBuffer, _partialHeaderBytesRead, copy);
                    _partialHeaderBytesRead += copy;
                    _inBytesUsed += copy;

                    Debug.Assert(_partialHeaderBytesRead <= _inputHeaderLen, "Read more bytes for header than required");
                    if (_partialHeaderBytesRead == _inputHeaderLen)
                    {
                        // All read
                        ReadOnlySpan<byte> header = _partialHeaderBuffer.AsSpan(0, TdsEnums.HEADER_LEN);
                        _partialHeaderBytesRead = 0;
                        _messageStatus = Packet.GetStatusFromHeader(header);
                        _inBytesPacket = Packet.GetDataLengthFromHeader(header);
                        _spid = Packet.GetSpidFromHeader(header);

                        SqlClientEventSource.Log.TryAdvancedTraceEvent("TdsParserStateObject.TryProcessHeader | ADV | State Object Id {0}, Client Connection Id {1}, Server process Id (SPID) {2}", _objectID, _parser?.Connection?.ClientConnectionId, _spid);
                    }
                    else
                    {
                        Debug.Assert(_inBytesUsed == _inBytesRead, "Did not use all data while reading partial header");

                        // Require more data
                        if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
                        {
                            // NOTE: ReadNetworkPacket does nothing if the parser state is closed or broken
                            // to avoid infinite loop, we raise an exception
                            ThrowExceptionAndWarning();
                            return TdsOperationStatus.Done;
                        }

                        TdsOperationStatus result = TryReadNetworkPacket();
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        if (IsTimeoutStateExpired)
                        {
                            ThrowExceptionAndWarning();
                            return TdsOperationStatus.Done;
                        }
                    }
                } while (_partialHeaderBytesRead != 0); // This is reset to 0 once we have read everything that we need

                AssertValidState();
            }
            else
            {
                // normal header processing...
                ReadOnlySpan<byte> header = _inBuff.AsSpan(_inBytesUsed, TdsEnums.HEADER_LEN);
                _messageStatus = Packet.GetStatusFromHeader(header);
                _inBytesPacket = Packet.GetDataLengthFromHeader(header);
                _spid = Packet.GetSpidFromHeader(header);
#if NET
                SqlClientEventSource.Log.TryAdvancedTraceEvent("TdsParserStateObject.TryProcessHeader | ADV | State Object Id {0}, Client Connection Id {1}, Server process Id (SPID) {2}", _objectID, _parser?.Connection?.ClientConnectionId, _spid);
#endif
                _inBytesUsed += _inputHeaderLen;

                AssertValidState();
            }

            if (_inBytesPacket < 0)
            {
                // either TDS stream is corrupted or there is multithreaded misuse of connection
                throw SQL.ParsingError();
            }

            return TdsOperationStatus.Done;
        }

        internal void SetBuffer(byte[] buffer, int inBytesUsed, int inBytesRead/*, [CallerMemberName] string caller = null*/)
        {
            _inBuff = buffer;
            _inBytesUsed = inBytesUsed;
            _inBytesRead = inBytesRead;
            _bufferEpoch++;
        }

        private bool TrySetBufferSecureStrings()
        {
            bool mustClearBuffer = false;

            if (_securePasswords != null)
            {
                for (int i = 0; i < _securePasswords.Length; i++)
                {
                    if (_securePasswords[i] != null)
                    {
                        IntPtr str = IntPtr.Zero;
                        try
                        {
                            str = Marshal.SecureStringToBSTR(_securePasswords[i]);
                            byte[] data = new byte[_securePasswords[i].Length * 2];
                            Marshal.Copy(str, data, 0, _securePasswords[i].Length * 2);
                            if (!BitConverter.IsLittleEndian)
                            {
                                Span<byte> span = data.AsSpan();
                                for (int ii = 0; ii < _securePasswords[i].Length * 2; ii += 2)
                                {
                                    short value = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(ii));
                                    BinaryPrimitives.WriteInt16BigEndian(span.Slice(ii), value);
                                }
                            }
                            TdsParserStaticMethods.ObfuscatePassword(data);
                            data.CopyTo(_outBuff, _securePasswordOffsetsInBuffer[i]);

                            mustClearBuffer = true;
                        }
                        finally
                        {
                            Marshal.ZeroFreeBSTR(str);
                        }
                    }
                }
            }

            return mustClearBuffer;
        }

        private volatile int _writeWakeThreshold;

        private static byte[] AllocateIoBuffer(int size)
        {
#if NET
            byte[] buf = GC.AllocateUninitializedArray<byte>(size, pinned: true);
            Array.Clear(buf, 0, Math.Min(size, TdsEnums.HEADER_LEN));
            return buf;
#else
            return new byte[size];
#endif
        }

        private byte[] RentSpareInBuffer(int size)
        {
            while (_spareInBufferCount > 0)
            {
                byte[] buf = _spareInBuffers[--_spareInBufferCount];
                _spareInBuffers[_spareInBufferCount] = null;
                if (buf != null)
                {
                    if (buf.Length == size)
                    {
                        return buf;
                    }
                    Array.Clear(buf, 0, buf.Length);
                }
            }

            return AllocateIoBuffer(size);
        }

        private byte[] RentOrAllocateIoBuffer(int minSize)
        {
            return minSize <= _packetSize ? RentSpareInBuffer(_packetSize) : AllocateIoBuffer(minSize);
        }

        private void ClearIfUnaliased(byte[] buffer)
        {
            if (buffer != null &&
                !ReferenceEquals(buffer, _inBuff) &&
                (_snapshot == null || !_snapshot.ContainsBuffer(buffer)))
            {
                Array.Clear(buffer, 0, buffer.Length);
            }
        }

        private Packet RentPacket(byte[] buffer, int currentLength, int dataLength = Packet.UnknownDataLength)
        {
            Packet packet = Interlocked.Exchange(ref _sparePacket0, null)
                ?? Interlocked.Exchange(ref _sparePacket1, null)
                ?? new Packet();
            packet.ResetForReuse(buffer, currentLength, dataLength);
            return packet;
        }

        private void ReturnPacket(Packet packet)
        {
            if (packet == null ||
                Volatile.Read(ref _spareBuffersDisposed) ||
                ReferenceEquals(packet, Volatile.Read(ref _partialPacket)))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _sparePacket0, packet, null) != null &&
                !ReferenceEquals(Volatile.Read(ref _sparePacket0), packet))
            {
                Interlocked.CompareExchange(ref _sparePacket1, packet, null);
            }

            if (Volatile.Read(ref _spareBuffersDisposed))
            {
                Interlocked.Exchange(ref _sparePacket0, null);
                Interlocked.Exchange(ref _sparePacket1, null);
            }
        }

        private void NormalizeInBufferToPacketSize()
        {
            if (_inBuff.Length != _packetSize ||
                ReferenceEquals(_inBuff, Volatile.Read(ref _partialPacket)?.Buffer) ||
                (_snapshot != null && _snapshot.ContainsBuffer(_inBuff)))
            {
                byte[] oldInBuff = _inBuff;
                NewBuffer(_packetSize);
                ReturnSpareInBuffer(oldInBuff);
            }
        }

        internal void ReturnSpareInBuffer(byte[] buffer)
        {
            if (buffer == null ||
                ReferenceEquals(buffer, _inBuff) ||
                ReferenceEquals(buffer, Volatile.Read(ref _partialPacket)?.Buffer) ||
                (_snapshot != null && _snapshot.ContainsBuffer(buffer)))
            {
                return;
            }

            // Leave explicit undersized probe buffers untouched and unpooled.
            if (buffer.Length < _packetSize)
            {
                return;
            }

            if (Volatile.Read(ref _spareBuffersDisposed) || buffer.Length > _packetSize)
            {
                Array.Clear(buffer, 0, buffer.Length);
                return;
            }

            if (_spareInBuffers != null)
            {
                for (int i = 0; i < _spareInBufferCount; i++)
                {
                    if (ReferenceEquals(_spareInBuffers[i], buffer))
                    {
                        return;
                    }
                }
            }

            if (_spareInBufferCount >= MaxSpareInBuffers)
            {
                Array.Clear(buffer, 0, buffer.Length);
                return;
            }

            _spareInBuffers ??= new byte[MaxSpareInBuffers][];
            _spareInBuffers[_spareInBufferCount++] = buffer;
        }

        private void ClearSpareInBuffers()
        {
            if (_spareInBuffers != null)
            {
                for (int i = 0; i < _spareInBufferCount; i++)
                {
                    byte[] buf = _spareInBuffers[i];
                    if (buf != null)
                    {
                        Array.Clear(buf, 0, buf.Length);
                        _spareInBuffers[i] = null;
                    }
                }
                _spareInBufferCount = 0;
            }
        }

        private byte[] RentSpareOutBuffer(int size)
        {
            ObjectPool<byte[]> pool = _spareOutBuffers;
            if (pool != null && Volatile.Read(ref _spareOutBufferSize) == size)
            {
                while (pool.TryGet(out byte[] buf))
                {
                    if (buf.Length == size)
                    {
                        return buf;
                    }
                    Array.Clear(buf, 0, buf.Length);
                }
            }

            return AllocateIoBuffer(size);
        }

        internal void ReturnSpareOutBuffer(byte[] buffer)
        {
            if (buffer == null)
            {
                return;
            }

            if (Volatile.Read(ref _spareBuffersDisposed) || Volatile.Read(ref _spareOutBufferSize) != buffer.Length)
            {
                Array.Clear(buffer, 0, buffer.Length);
                return;
            }

            ObjectPool<byte[]> pool = _spareOutBuffers;
            if (pool == null)
            {
                ObjectPool<byte[]> created = new ObjectPool<byte[]>(MaxSpareOutBuffers);
                pool = Interlocked.CompareExchange(ref _spareOutBuffers, created, null) ?? created;
            }

            if (!pool.TryReturn(buffer))
            {
                Array.Clear(buffer, 0, buffer.Length);
            }
            else if (Volatile.Read(ref _spareBuffersDisposed))
            {
                while (pool.TryGet(out byte[] leaked))
                {
                    Array.Clear(leaked, 0, leaked.Length);
                }
            }
        }

        private void ClearSpareOutBuffers(int newSize)
        {
            Volatile.Write(ref _spareOutBufferSize, newSize);
            ObjectPool<byte[]> pool = _spareOutBuffers;
            if (pool != null)
            {
                while (pool.TryGet(out byte[] buf))
                {
                    Array.Clear(buf, 0, buf.Length);
                }
            }
        }

        internal void NewBuffer(int size)
        {
            _inBuff = RentSpareInBuffer(size);
            _inBytesUsed = 0;
            _inBytesRead = 0;
            _bufferEpoch++;
        }

        internal void EnsureNoUnreadDataBeforeTls()
        {
            // The packet multiplexer can hold data received after the pre-login response in
            // _partialPacket, so it must be rejected along with the active buffer state.
            if (_inBytesUsed != _inBytesRead ||
                _inBytesPacket != 0 ||
                _partialHeaderBytesRead != 0 ||
                _partialPacket != null)
            {
                throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
            }
        }

        internal ReadOnlySpan<byte> GetAvailableMetadataSpan(out int epoch)
        {
            epoch = _bufferEpoch;
            int available = Math.Min(_inBytesPacket, _inBytesRead - _inBytesUsed);
            return available > 0 ? new ReadOnlySpan<byte>(_inBuff, _inBytesUsed, available) : ReadOnlySpan<byte>.Empty;
        }

        internal byte[] CurrentInBuffer => _inBuff;

        internal int CurrentBufferEpoch => _bufferEpoch;

        internal void ConsumeContiguousMetadataBytes(int byteCount)
        {
            Debug.Assert(byteCount > 0 && byteCount <= Math.Min(_inBytesPacket, _inBytesRead - _inBytesUsed));
            _inBytesUsed += byteCount;
            _inBytesPacket -= byteCount;
            HasReceivedColumnMetadata = true;
            AssertValidState();
        }

        // This ensure that there is data available to be read in the buffer and that the header has been processed
        // NOTE: This method (and all it calls) should be retryable without replaying a snapshot
        internal TdsOperationStatus TryPrepareBuffer()
        {
            Debug.Assert(_inBuff != null, "packet buffer should not be null!");

            // Header spans packets, or we haven't read the header yet - process header
            if ((_inBytesPacket == 0) && (_inBytesUsed < _inBytesRead))
            {
                _bufferEpoch++;
                TdsOperationStatus result = TryProcessHeader();
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                Debug.Assert(_inBytesPacket != 0, "_inBytesPacket cannot be 0 after processing header!");
                AssertValidState();
            }

            // If we're out of data, need to read more
            if (_inBytesUsed == _inBytesRead)
            {
                _bufferEpoch++;
                // If the _inBytesPacket is not zero, then we have data left in the packet, but the data in the packet
                // spans the buffer, so we can read any amount of data possible, and we do not need to call ProcessHeader
                // because there isn't a header at the beginning of the data that we are reading.
                if (_inBytesPacket > 0)
                {
                    TdsOperationStatus result = TryReadNetworkPacket();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
                else if (_inBytesPacket == 0)
                {
                    // Else we have finished the packet and so we must read as much data as possible
                    TdsOperationStatus result = TryReadNetworkPacket();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    result = TryProcessHeader();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    Debug.Assert(_inBytesPacket != 0, "_inBytesPacket cannot be 0 after processing header!");
                    if (_inBytesUsed == _inBytesRead)
                    {
                        // we read a header but didn't get anything else except it
                        // VSTS 219884: it can happen that the TDS packet header and its data are split across two network packets.
                        // Read at least one more byte to get/cache the first data portion of this TDS packet
                        result = TryReadNetworkPacket();
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }
                }
                else
                {
                    Debug.Fail("entered negative _inBytesPacket loop");
                }
                AssertValidState();
            }

            return TdsOperationStatus.Done;
        }

        internal bool _preferJsonString;

        internal void ResetBuffer()
        {
            _outBytesUsed = _outputHeaderLen;
            _preferJsonString = false;
        }

        internal void ResetPacketCounters()
        {
            _outputPacketNumber = 1;
            _outputPacketCount = 0;
        }

        internal bool SetPacketSize(int size)
        {
            if (size > TdsEnums.MAX_PACKET_SIZE)
            {
                throw SQL.InvalidPacketSize();
            }
            Debug.Assert(size >= 1, "Cannot set packet size to less than 1.");
            Debug.Assert((_outBuff == null && _inBuff == null) ||
                          (_outBuff.Length == _packetSize),
                          "Buffers are not in consistent state");
            Debug.Assert((_outBuff == null && _inBuff == null) ||
                          this == _parser._physicalStateObj,
                          "SetPacketSize should only be called on a stateObj with null buffers on the physicalStateObj!");
            Debug.Assert(_inBuff == null
                          ||
                          (
                           _outBytesUsed == (_outputHeaderLen + BitConverter.ToInt32(_outBuff, _outputHeaderLen)) &&
                           _outputPacketNumber == 1)
                          ||
                          (_outBytesUsed == _outputHeaderLen && _outputPacketNumber == 1),
                          "SetPacketSize called with data in the buffer!");

            SqlClientEventSource.Log.TryTraceEvent("{0}.{1} | Info | State Object Id {2}, Setting packet size to {3}",
                nameof(TdsParserStateObject), nameof(SetPacketSize), _objectID, size);

            bool packetSizeChanged = _outBuff == null || _packetSize != size;
            if (packetSizeChanged || _inBuff == null || _inBuff.Length != size)
            {
                // Validate bounds BEFORE mutating _packetSize or clearing spare pools.
                int remainingData = 0;
                if (_inBuff != null && size != _inBuff.Length && _inBytesRead > _inBytesUsed)
                {
                    remainingData = _inBytesRead - _inBytesUsed;
                    if (remainingData > _inBuff.Length - _inBytesUsed || size < remainingData)
                    {
                        string errormessage = StringsHelper.GetString(Strings.SQL_InvalidInternalPacketSize) + ' ' + _inBuff.Length + ", " + _inBytesUsed + ", " + remainingData + ", " + size;
                        throw SQL.InvalidInternalPacketSize(errormessage);
                    }
                }

                if (packetSizeChanged)
                {
                    _packetSize = size;
                    ClearSpareInBuffers();
                    ClearSpareOutBuffers(size);
                }

                // Allocate or re-allocate _inBuff.
                if (_inBuff == null)
                {
                    NewBuffer(size);
                }
                else if (size != _inBuff.Length)
                {
                    // If new size is other than existing...
                    if (remainingData > 0)
                    {
                        // if we still have data left in the buffer we must keep that array reference and then copy into new one
                        byte[] temp = _inBuff;
                        byte[] inBuff = packetSizeChanged ? AllocateIoBuffer(size) : RentSpareInBuffer(size);
                        Buffer.BlockCopy(temp, _inBytesUsed, inBuff, 0, remainingData);
                        SetBuffer(inBuff, 0, remainingData);
                        if (!packetSizeChanged)
                        {
                            ReturnSpareInBuffer(temp);
                        }

                        AssertValidState();
                    }
                    else
                    {
                        // buffer is empty - switch to a buffer of the target size
                        byte[] temp = _inBuff;
                        NewBuffer(size);
                        if (!packetSizeChanged)
                        {
                            ReturnSpareInBuffer(temp);
                        }
                    }
                }

                if (packetSizeChanged)
                {
                    // Always re-allocate _outBuff - assert is above to verify state.
                    if (_outBuff == null || _outBuff.Length != size)
                    {
                        _outBuff = AllocateIoBuffer(size);
                    }
                    _outBytesUsed = _outputHeaderLen;

                    AssertValidState();
                    return true;
                }

                AssertValidState();
            }

            return false;
        }

        internal int GetPacketSize()
        {
            return _packetSize;
        }

        ///////////////////////////////////////
        // Buffer read methods - data values //
        ///////////////////////////////////////

        // look at the next byte without pulling it off the wire, don't just return _inBytesUsed since we may
        // have to go to the network to get the next byte.
        internal TdsOperationStatus TryPeekByte(out byte value)
        {
            TdsOperationStatus result = TryReadByte(out value);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // now do fixup
            _inBytesPacket++;
            _inBytesUsed--;

            AssertValidState();
            return TdsOperationStatus.Done;
        }

        // Takes a byte array, an offset, and a len and fills the array from the offset to len number of
        // bytes from the in buffer.
        public TdsOperationStatus TryReadByteArray(Span<byte> buff, int len)
        {
            return TryReadByteArray(buff, len, out _, 0, false);
        }

        public TdsOperationStatus TryReadByteArray(Span<byte> buff, int len, out int totalRead)
        {
            return TryReadByteArray(buff, len, out totalRead, 0, false);
        }

        // NOTE: This method must be retriable WITHOUT replaying a snapshot
        // Every time you call this method increment the offset and decrease len by the value of totalRead
        public TdsOperationStatus TryReadByteArray(Span<byte> buff, int len, out int totalRead, int startOffset, bool writeDataSizeToSnapshot)
        {
            totalRead = 0;

#if DEBUG
            if (_snapshot != null && _snapshot.DoPend())
            {
                _networkPacketTaskSource = new TaskCompletionSource<object>();
                Interlocked.MemoryBarrier();

                if (s_forcePendingReadsToWaitForUser)
                {
                    _realNetworkPacketTaskSource = new TaskCompletionSource<object>();
                    _realNetworkPacketTaskSource.SetResult(null);
                }
                else
                {
                    _networkPacketTaskSource.TrySetResult(null);
                }
                return TdsOperationStatus.InvalidData;
            }
#endif

            Debug.Assert(buff.IsEmpty || buff.Length >= len, "Invalid length sent to ReadByteArray()!");


            totalRead += startOffset;
            len -= startOffset;

            // loop through and read up to array length
            while (len > 0)
            {
                if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
                {
                    TdsOperationStatus result = TryPrepareBuffer();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                int bytesToRead = Math.Min(len, Math.Min(_inBytesPacket, _inBytesRead - _inBytesUsed));
                Debug.Assert(bytesToRead > 0, "0 byte read in TryReadByteArray");
                if (!buff.IsEmpty)
                {
                    ReadOnlySpan<byte> copyFrom = new ReadOnlySpan<byte>(_inBuff, _inBytesUsed, bytesToRead);
                    Span<byte> copyTo = buff.Slice(totalRead, bytesToRead);
                    copyFrom.CopyTo(copyTo);
                }

                totalRead += bytesToRead;
                _inBytesUsed += bytesToRead;
                _inBytesPacket -= bytesToRead;
                len -= bytesToRead;

                if (writeDataSizeToSnapshot)
                {
                    AddSnapshotDataSize(bytesToRead);
                }

                AssertValidState();
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadByteArray(Span<byte> buff, int len, out int totalRead, bool writeRunningSizeToSnapshot, int runningBaseOffset)
        {
            totalRead = 0;

#if DEBUG
            if (_snapshot != null && _snapshot.DoPend())
            {
                _networkPacketTaskSource = new TaskCompletionSource<object>();
                Interlocked.MemoryBarrier();

                if (s_forcePendingReadsToWaitForUser)
                {
                    _realNetworkPacketTaskSource = new TaskCompletionSource<object>();
                    _realNetworkPacketTaskSource.SetResult(null);
                }
                else
                {
                    _networkPacketTaskSource.TrySetResult(null);
                }
                return TdsOperationStatus.InvalidData;
            }
#endif

            Debug.Assert(buff.IsEmpty || buff.Length >= len, "Invalid length sent to ReadByteArray()!");

            while (len > 0)
            {
                if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
                {
                    TdsOperationStatus result = TryPrepareBuffer();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                int bytesToRead = Math.Min(len, Math.Min(_inBytesPacket, _inBytesRead - _inBytesUsed));
                Debug.Assert(bytesToRead > 0, "0 byte read in TryReadByteArray");
                if (!buff.IsEmpty)
                {
                    ReadOnlySpan<byte> copyFrom = new ReadOnlySpan<byte>(_inBuff, _inBytesUsed, bytesToRead);
                    Span<byte> copyTo = buff.Slice(totalRead, bytesToRead);
                    copyFrom.CopyTo(copyTo);
                }

                totalRead += bytesToRead;
                _inBytesUsed += bytesToRead;
                _inBytesPacket -= bytesToRead;
                len -= bytesToRead;

                if (writeRunningSizeToSnapshot)
                {
                    SetSnapshotRunningDataSize(runningBaseOffset + totalRead);
                }

                AssertValidState();
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadByteArrayWithContinue(int length, bool isPlp, out byte[] value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            // Legacy non-PLP lengths are 32-bit protocol values. A malformed 0xFFFFFFFF reaches
            // here as -1, which must not be treated as an empty value and leave bytes unconsumed.
            if (!isPlp && length < 0)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, length);
            }

            byte[] buf = null;
            RequestContinue(true);
            (bool canContinue, bool _, bool isContinuing) = GetSnapshotStatuses();

            if (isPlp)
            {
                if (!isContinuing && TryReadPlpBytesSingleChunkFast(canContinue, out value))
                {
                    return TdsOperationStatus.Done;
                }

                bool compatibilityMode = LocalAppContextSwitches.UseCompatibilityAsyncBehaviour;
                TdsOperationStatus result = TryReadPlpBytes(ref buf, 0, int.MaxValue, out length, canContinue && !compatibilityMode, canContinue && !compatibilityMode, compatibilityMode);
                if (result != TdsOperationStatus.Done)
                {
                    value = null;
                    return result;
                }

                if (buf != null && buf.Length != length)
                {
                    Array.Resize(ref buf, length);
                }

                AssertValidState();
            }
            else
            {
                int startOffset = 0;
                if (canContinue)
                {
                    buf = TryTakeSnapshotStorage() as byte[];
                    Debug.Assert(buf != null || !isContinuing, "if continuing stored buffer must be present to contain previous data to continue from");
                    Debug.Assert(buf == null || buf.Length == length, "stored buffer length must be null or must have been created with the correct length");

                    if (buf != null)
                    {
                        startOffset = GetSnapshotTotalSize();
                    }
                }

                if (buf == null || buf.Length < length)
                {
                    buf = new byte[length];
                }

                TdsOperationStatus result = TryReadByteArray(buf, length, out _, startOffset, canContinue);

                if (result != TdsOperationStatus.Done)
                {
                    if (result == TdsOperationStatus.NeedMoreData)
                    {
                        if (canContinue)
                        {
                            SetSnapshotStorage(buf);
                        }
                    }
                    value = null;
                    return result;
                }

                AssertValidState();

            }

            value = buf;
            return TdsOperationStatus.Done;
        }

        // Takes no arguments and returns a byte from the buffer.  If the buffer is empty, it is filled
        // before the byte is returned.
        internal TdsOperationStatus TryReadByte(out byte value)
        {
            Debug.Assert(_inBytesUsed >= 0 && _inBytesUsed <= _inBytesRead, "ERROR - TDSParser: _inBytesUsed < 0 or _inBytesUsed > _inBytesRead");
            value = 0;

#if DEBUG
            if (_snapshot != null && _snapshot.DoPend())
            {
                _networkPacketTaskSource = new TaskCompletionSource<object>();
                Interlocked.MemoryBarrier();

                if (s_forcePendingReadsToWaitForUser)
                {
                    _realNetworkPacketTaskSource = new TaskCompletionSource<object>();
                    _realNetworkPacketTaskSource.SetResult(null);
                }
                else
                {
                    _networkPacketTaskSource.TrySetResult(null);
                }
                return TdsOperationStatus.InvalidData;
            }
#endif

            if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
            {
                TdsOperationStatus result = TryPrepareBuffer();
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // decrement the number of bytes left in the packet
            _inBytesPacket--;

            Debug.Assert(_inBytesPacket >= 0, "ERROR - TDSParser: _inBytesPacket < 0");

            // return the byte from the buffer and increment the counter for number of bytes used in the in buffer
            value = (_inBuff[_inBytesUsed++]);

            AssertValidState();
            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadChar(out char value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            if (((_inBytesUsed + 2) > _inBytesRead) || (_inBytesPacket < 2))
            {
                // If the char isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.
                TdsOperationStatus result = TryReadByteArray(_bTmp, 2);
                if (result != TdsOperationStatus.Done)
                {
                    value = '\0';
                    return result;
                }

                AssertValidState();
                value = (char)BinaryPrimitives.ReadUInt16LittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire char is in the packet and in the buffer, so just return it
                // and take care of the counters.
                value = (char)BinaryPrimitives.ReadUInt16LittleEndian(_inBuff.AsSpan(_inBytesUsed));
                _inBytesUsed += 2;
                _inBytesPacket -= 2;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadInt16(out short value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            if (((_inBytesUsed + 2) > _inBytesRead) || (_inBytesPacket < 2))
            {
                // If the int16 isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.
                TdsOperationStatus result = TryReadByteArray(_bTmp, 2);
                if (result != TdsOperationStatus.Done)
                {
                    value = default;
                    return result;
                }

                AssertValidState();
                value = BinaryPrimitives.ReadInt16LittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire int16 is in the packet and in the buffer, so just return it
                // and take care of the counters.
                value = BinaryPrimitives.ReadInt16LittleEndian(_inBuff.AsSpan(_inBytesUsed));
                _inBytesUsed += 2;
                _inBytesPacket -= 2;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadInt32(out int value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            if (((_inBytesUsed + 4) > _inBytesRead) || (_inBytesPacket < 4))
            {
                // If the int isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.
                TdsOperationStatus result = TryReadByteArray(_bTmp, 4);
                if (result != TdsOperationStatus.Done)
                {
                    value = 0;
                    return result;
                }

                AssertValidState();
                value = BinaryPrimitives.ReadInt32LittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire int is in the packet and in the buffer, so just return it
                // and take care of the counters.
                value = BinaryPrimitives.ReadInt32LittleEndian(_inBuff.AsSpan(_inBytesUsed));
                _inBytesUsed += 4;
                _inBytesPacket -= 4;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        // This method is safe to call when doing async without snapshot
        internal TdsOperationStatus TryReadInt64(out long value)
        {
            if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
            {
                TdsOperationStatus result = TryPrepareBuffer();
                if (result != TdsOperationStatus.Done)
                {
                    value = 0;
                    return result;
                }
            }

            if ((_bTmpRead > 0) || (((_inBytesUsed + 8) > _inBytesRead) || (_inBytesPacket < 8)))
            {
                // If the long isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.

                int bytesRead;
                TdsOperationStatus result = TryReadByteArray(_bTmp.AsSpan(start: _bTmpRead), 8 - _bTmpRead, out bytesRead);
                if (result != TdsOperationStatus.Done)
                {
                    Debug.Assert(_bTmpRead + bytesRead <= 8, "Read more data than required");
                    _bTmpRead += bytesRead;
                    value = 0;
                    return result;
                }
                else
                {
                    Debug.Assert(_bTmpRead + bytesRead == 8, "TryReadByteArray returned true without reading all data required");
                    _bTmpRead = 0;
                    AssertValidState();
                    value = BinaryPrimitives.ReadInt64LittleEndian(_bTmp);
                    return TdsOperationStatus.Done;
                }
            }
            else
            {
                // The entire long is in the packet and in the buffer, so just return it
                // and take care of the counters.

                value = BinaryPrimitives.ReadInt64LittleEndian(_inBuff.AsSpan(_inBytesUsed));

                _inBytesUsed += 8;
                _inBytesPacket -= 8;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadUInt16(out ushort value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            if (((_inBytesUsed + 2) > _inBytesRead) || (_inBytesPacket < 2))
            {
                // If the uint16 isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.
                TdsOperationStatus result = TryReadByteArray(_bTmp, 2);
                if (result != TdsOperationStatus.Done)
                {
                    value = default;
                    return result;
                }

                AssertValidState();
                value = BinaryPrimitives.ReadUInt16LittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire uint16 is in the packet and in the buffer, so just return it
                // and take care of the counters.
                value = BinaryPrimitives.ReadUInt16LittleEndian(_inBuff.AsSpan(_inBytesUsed));
                _inBytesUsed += 2;
                _inBytesPacket -= 2;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        // This method is safe to call when doing async without replay
        internal TdsOperationStatus TryReadUInt32(out uint value)
        {
            if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
            {
                TdsOperationStatus result = TryPrepareBuffer();
                if (result != TdsOperationStatus.Done)
                {
                    value = 0;
                    return result;
                }
            }

            if ((_bTmpRead > 0) || (((_inBytesUsed + 4) > _inBytesRead) || (_inBytesPacket < 4)))
            {
                // If the int isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.

                int bytesRead;
                TdsOperationStatus result = TryReadByteArray(_bTmp.AsSpan(start: _bTmpRead), 4 - _bTmpRead, out bytesRead);
                if (result != TdsOperationStatus.Done)
                {
                    Debug.Assert(_bTmpRead + bytesRead <= 4, "Read more data than required");
                    _bTmpRead += bytesRead;
                    value = 0;
                    return result;
                }
                else
                {
                    Debug.Assert(_bTmpRead + bytesRead == 4, "TryReadByteArray returned true without reading all data required");
                    _bTmpRead = 0;
                    AssertValidState();
                    value = BinaryPrimitives.ReadUInt32LittleEndian(_bTmp);
                    return TdsOperationStatus.Done;
                }
            }
            else
            {
                // The entire int is in the packet and in the buffer, so just return it
                // and take care of the counters.

                value = BinaryPrimitives.ReadUInt32LittleEndian(_inBuff.AsSpan(_inBytesUsed));

                _inBytesUsed += 4;
                _inBytesPacket -= 4;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadSingle(out float value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            if (((_inBytesUsed + 4) > _inBytesRead) || (_inBytesPacket < 4))
            {
                // If the float isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.

                TdsOperationStatus result = TryReadByteArray(_bTmp, 4);
                if (result != TdsOperationStatus.Done)
                {
                    value = default;
                    return result;
                }

                AssertValidState();
                value = BinaryPrimitives.ReadSingleLittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire float is in the packet and in the buffer, so just return it
                // and take care of the counters.

                value = BinaryPrimitives.ReadSingleLittleEndian(_inBuff.AsSpan(_inBytesUsed));

                _inBytesUsed += 4;
                _inBytesPacket -= 4;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadDouble(out double value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            if (((_inBytesUsed + 8) > _inBytesRead) || (_inBytesPacket < 8))
            {
                // If the double isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.

                TdsOperationStatus result = TryReadByteArray(_bTmp, 8);
                if (result != TdsOperationStatus.Done)
                {
                    value = default;
                    return result;
                }

                AssertValidState();
                value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(_bTmp));
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire double is in the packet and in the buffer, so just return it
                // and take care of the counters.

                value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(_inBuff.AsSpan(_inBytesUsed)));

                _inBytesUsed += 8;
                _inBytesPacket -= 8;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadString(int length, out string value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            int cBytes = length << 1;

            if (((_inBytesUsed + cBytes) > _inBytesRead) || (_inBytesPacket < cBytes))
            {
                if (_snapshot == null)
                {
                    byte[] rented = ArrayPool<byte>.Shared.Rent(cBytes);
                    try
                    {
                        TdsOperationStatus res = TryReadByteArray(rented.AsSpan(0, cBytes), cBytes);
                        if (res != TdsOperationStatus.Done)
                        {
                            value = null;
                            return res;
                        }

                        AssertValidState();
                        value = Encoding.Unicode.GetString(rented.AsSpan(0, cBytes));
                        return TdsOperationStatus.Done;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                TdsOperationStatus result = TryReadByteArrayWithContinue(cBytes, isPlp: false, out byte[] buf);
                if (result != TdsOperationStatus.Done)
                {
                    value = null;
                    return result;
                }

                AssertValidState();
                value = Encoding.Unicode.GetString(buf, 0, cBytes);
                return TdsOperationStatus.Done;
            }
            else
            {
                int offset = _inBytesUsed;
                _inBytesUsed += cBytes;
                _inBytesPacket -= cBytes;

                AssertValidState();
                value = Encoding.Unicode.GetString(_inBuff.AsSpan(offset, cBytes));
                return TdsOperationStatus.Done;
            }
        }

        internal bool TryReadPlpJsonStringFast(out string value)
        {
            if (_snapshot == null)
            {
                return TryReadContiguousSingleChunkPlpString(System.Text.Encoding.UTF8, canContinue: false, out value);
            }

            value = null;
            return false;
        }

        internal bool TryReadPlpBytesSingleChunkFast(out byte[] value)
        {
            if (_snapshot == null)
            {
                return TryReadPlpBytesSingleChunkFast(canContinue: false, out value);
            }

            value = null;
            return false;
        }

        internal bool TryReadPlpBytesSingleChunkFast(bool canContinue, out byte[] value)
        {
            if (_bTmpRead == 0)
            {
                if (_longlen == 0 && _longlenleft == 0)
                {
                    if (canContinue)
                    {
                        SetSnapshotStorage(null);
                        ClearSnapshotDataSize();
                    }

                    AssertValidState();
                    value = Array.Empty<byte>();
                    return true;
                }

                if (_longlenleft > 0
                    && _longlenleft <= (ulong)(int.MaxValue - 4)
                    && ((_longlen == _longlenleft) || (_longlen == TdsEnums.SQL_PLP_UNKNOWNLEN)))
                {
                    int chunkLen = (int)_longlenleft;
                    if (chunkLen <= (_inBytesPacket - 4)
                        && chunkLen <= ((_inBytesRead - _inBytesUsed) - 4)
                        && BinaryPrimitives.ReadUInt32LittleEndian(_inBuff.AsSpan(_inBytesUsed + chunkLen, 4)) == TdsEnums.SQL_PLP_CHUNK_TERMINATOR)
                    {
                        int startOffset = _inBytesUsed;
                        byte[] arr = new byte[chunkLen];
                        Buffer.BlockCopy(_inBuff, startOffset, arr, 0, chunkLen);

                        _inBytesUsed += chunkLen + 4;
                        _inBytesPacket -= chunkLen + 4;
                        _longlenleft = 0;
                        _longlen = 0;

                        if (canContinue)
                        {
                            SetSnapshotStorage(null);
                            ClearSnapshotDataSize();
                        }

                        AssertValidState();
                        value = arr;
                        return true;
                    }
                }
            }

            value = null;
            return false;
        }

        internal bool TryReadContiguousSingleChunkPlpString(System.Text.Encoding encoding, bool canContinue, out string value)
        {
            if (_bTmpRead == 0
                && _longlenleft > 0
                && _longlenleft <= (ulong)(int.MaxValue - 4)
                && ((_longlen == _longlenleft) || (_longlen == TdsEnums.SQL_PLP_UNKNOWNLEN)))
            {
                int chunkLen = (int)_longlenleft;
                if (chunkLen <= (_inBytesPacket - 4)
                    && chunkLen <= ((_inBytesRead - _inBytesUsed) - 4)
                    && BinaryPrimitives.ReadUInt32LittleEndian(_inBuff.AsSpan(_inBytesUsed + chunkLen, 4)) == TdsEnums.SQL_PLP_CHUNK_TERMINATOR)
                {
                    int startOffset = _inBytesUsed;
                    _inBytesUsed += chunkLen + 4;
                    _inBytesPacket -= chunkLen + 4;
                    _longlenleft = 0;
                    _longlen = 0;

                    if (canContinue)
                    {
                        SetSnapshotStorage(null);
                        ClearSnapshotDataSize();
                    }

                    AssertValidState();
                    value = encoding.GetString(_inBuff.AsSpan(startOffset, chunkLen));
                    return true;
                }
            }

            value = null;
            return false;
        }

        internal TdsOperationStatus TryReadStringWithEncoding(int length, System.Text.Encoding encoding, bool isPlp, out string value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            if (encoding == null)
            {
                // Need to skip the current column before throwing the error - this ensures that the state shared between this and the data reader is consistent when calling DrainData
                if (isPlp)
                {
                    TdsOperationStatus result = _parser.TrySkipPlpValue((ulong)length, this, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        value = null;
                        return result;
                    }
                }
                else
                {
                    TdsOperationStatus result = TrySkipBytes(length);
                    if (result != TdsOperationStatus.Done)
                    {
                        value = null;
                        return result;
                    }
                }

                _parser.ThrowUnsupportedCollationEncountered(this);
            }
            byte[] buf = null;
            int offset = 0;
            RequestContinue(true);
            (bool canContinue, bool isStarting, bool isContinuing) = GetSnapshotStatuses();

            if (isPlp)
            {
                if (!isContinuing && TryReadContiguousSingleChunkPlpString(encoding, canContinue, out value))
                {
                    return TdsOperationStatus.Done;
                }

                bool compatibilityMode = LocalAppContextSwitches.UseCompatibilityAsyncBehaviour;
                TdsOperationStatus result = TryReadPlpBytes(ref buf, 0, int.MaxValue, out length, canContinue && !compatibilityMode, canContinue && !compatibilityMode, compatibilityMode);
                if (result != TdsOperationStatus.Done)
                {
                    value = null;
                    return result;
                }

                if (buf != null && buf.Length != length)
                {
                    Array.Resize(ref buf, length);
                }

                AssertValidState();
            }
            else
            {
                if (((_inBytesUsed + length) > _inBytesRead) || (_inBytesPacket < length))
                {
                    int startOffset = 0;
                    if (canContinue)
                    {
                        buf = TryTakeSnapshotStorage() as byte[];
                        Debug.Assert(buf != null || !isContinuing, "if continuing stored buffer must be present to contain previous data to continue from");
                        Debug.Assert(buf == null || buf.Length == length, "stored buffer length must be null or must have been created with the correct length");

                        if (buf != null)
                        {
                            startOffset = GetSnapshotTotalSize();
                        }
                    }

                    if (buf == null || buf.Length < length)
                    {
                        if (!canContinue)
                        {
                            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
                            try
                            {
                                TdsOperationStatus rentedResult = TryReadByteArray(rented, length, out _, 0, false);
                                if (rentedResult != TdsOperationStatus.Done)
                                {
                                    value = null;
                                    return rentedResult;
                                }

                                AssertValidState();
                                value = encoding.GetString(rented, 0, length);
                                return TdsOperationStatus.Done;
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(rented);
                            }
                        }

                        buf = new byte[length];
                    }

                    TdsOperationStatus result = TryReadByteArray(buf, length, out _, startOffset, canContinue);

                    if (result != TdsOperationStatus.Done)
                    {
                        if (result == TdsOperationStatus.NeedMoreData)
                        {
                            if (canContinue)
                            {
                                SetSnapshotStorage(buf);
                            }
                        }
                        value = null;
                        return result;
                    }

                    AssertValidState();
                }
                else
                {
                    // assign local to point to _inBuff
                    buf = _inBuff;
                    offset = _inBytesUsed;
                    _inBytesUsed += length;
                    _inBytesPacket -= length;

                    AssertValidState();
                }
            }

            // BCL optimizes to not use char[] underneath
            value = encoding.GetString(buf, offset, length);
            return TdsOperationStatus.Done;
        }

        internal ulong ReadPlpLength(bool returnPlpNullIfNull)
        {
            ulong value;
            Debug.Assert(_syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryReadPlpLength(returnPlpNullIfNull, out value);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return value;
        }

        // Reads the length of either the entire data or the length of the next chunk in a
        //   partially length prefixed data
        // After this call, call  ReadPlpBytes/ReadPlpUnicodeChars until the specified length of data
        // is consumed. Repeat this until ReadPlpLength returns 0 in order to read the
        // entire stream.
        // When this function returns 0, it means the data stream is read completely and the
        // plp state in the tdsparser is cleaned.
        internal TdsOperationStatus TryReadPlpLength(bool returnPlpNullIfNull, out ulong lengthLeft)
        {
            uint chunklen;
            // bool firstchunk = false;
            bool isNull = false;

            Debug.Assert(_longlenleft == 0, "Out of sync length read request");
            if (_longlen == 0)
            {
                // First chunk is being read. Find out what type of chunk it is
                long value;
                TdsOperationStatus result = TryReadInt64(out value);
                if (result != TdsOperationStatus.Done)
                {
                    lengthLeft = 0;
                    return result;
                }
                _longlen = (ulong)value;
                // firstchunk = true;
            }

            if (_longlen == TdsEnums.SQL_PLP_NULL)
            {
                _longlen = 0;
                _longlenleft = 0;
                isNull = true;
            }
            else
            {
                // Data is coming in uint chunks, read length of next chunk
                TdsOperationStatus result = TryReadUInt32(out chunklen);
                if (result != TdsOperationStatus.Done)
                {
                    lengthLeft = 0;
                    return result;
                }
                if (chunklen == TdsEnums.SQL_PLP_CHUNK_TERMINATOR)
                {
                    _longlenleft = 0;
                    _longlen = 0;
                }
                else
                {
                    _longlenleft = chunklen;
                }
            }

            AssertValidState();

            if (isNull && returnPlpNullIfNull)
            {
                lengthLeft = TdsEnums.SQL_PLP_NULL;
                return TdsOperationStatus.Done;
            }

            lengthLeft = _longlenleft;
            return TdsOperationStatus.Done;
        }

        internal int ReadPlpBytesChunk(byte[] buff, int offset, int len)
        {
            Debug.Assert(_syncOverAsync, "Should not attempt pends in a synchronous call");
            Debug.Assert(_longlenleft > 0, "Read when no data available");

            int value;
            int bytesToRead = (int)Math.Min(_longlenleft, (ulong)len);
            TdsOperationStatus result = TryReadByteArray(buff.AsSpan(offset), bytesToRead, out value);
            _longlenleft -= (ulong)bytesToRead;
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return value;
        }

        internal TdsOperationStatus TryReadPlpBytes(ref byte[] buff, int offset, int len, out int totalBytesRead)
        {
            bool canContinue = false;
            bool compatibilityMode = LocalAppContextSwitches.UseCompatibilityAsyncBehaviour;
            if (!compatibilityMode)
            {
                (canContinue, _, _) = GetSnapshotStatuses();
            }
            return TryReadPlpBytes(ref buff, offset, len, out totalBytesRead, canContinue, canContinue, compatibilityMode);
        }

        // Reads the requested number of bytes from a plp data stream, or the entire data if
        // requested length is -1 or larger than the actual length of data. First call to this method
        //  should be preceeded by a call to ReadPlpLength or ReadDataLength.
        // Returns the actual bytes read.
        // NOTE: This method must be retriable WITHOUT replaying a snapshot
        // Every time you call this method increment the offset and decrease len by the value of totalBytesRead
        internal TdsOperationStatus TryReadPlpBytes(ref byte[] buff, int offset, int len, out int totalBytesRead, bool canContinue, bool writeDataSizeToSnapshot, bool compatibilityMode)
        {
            totalBytesRead = 0;

            if (_longlen == 0)
            {
                Debug.Assert(_longlenleft == 0);
                if (buff == null)
                {
                    buff = Array.Empty<byte>();
                }

                AssertValidState();
                if (writeDataSizeToSnapshot && canContinue && _snapshot != null)
                {
                    // if there is a snapshot which it contains a stored plp buffer take it
                    // and try to use it if it is the right length
                    byte[] existingBuff = TryTakeSnapshotStorage() as byte[];
                    if (existingBuff != null)
                    {
                        buff = existingBuff;
                        totalBytesRead = _snapshot.GetPacketDataOffset();
                    }
                }
                return TdsOperationStatus.Done;       // No data
            }

            Debug.Assert(_longlen != TdsEnums.SQL_PLP_NULL, "Out of sync plp read request");
            Debug.Assert((buff == null && offset == 0) || (buff.Length >= offset + len), "Invalid length sent to ReadPlpBytes()!");

            int bytesLeft = len;

            // If total length is known up front, allocate the whole buffer in one shot instead of realloc'ing and copying over each time
            if (buff == null && _longlen != TdsEnums.SQL_PLP_UNKNOWNLEN)
            {
                if (_snapshot != null)
                {
                    if (compatibilityMode && _snapshotStatus != SnapshotStatus.NotActive)
                    {
                        // legacy replay path perf optimization
                        // if there is a snapshot which contains a stored plp buffer take it
                        // and try to use it if it is the right length
                        buff = TryTakeSnapshotStorage() as byte[];
                    }
                    else
                    {
                        // if there is a snapshot which it contains a stored plp buffer take it
                        // and try to use it if it is the right length
                        buff = TryTakeSnapshotStorage() as byte[];
                        if (buff != null && writeDataSizeToSnapshot && canContinue)
                        {
                            offset = _snapshot.GetPacketDataOffset();
                            totalBytesRead = offset;
                        }
                    }
                }


                if ((ulong)(buff?.Length ?? 0) != _longlen)
                {
                    // if the buffer is null or the wrong length create one to use
                    buff = new byte[(Math.Min((int)_longlen, len))];
                }
            }

            if (_longlenleft == 0)
            {
                TdsOperationStatus result = TryReadPlpLength(false, out _);
                if (result != TdsOperationStatus.Done || _longlenleft == 0)
                {
                    if (_snapshot != null)
                    {
                        if (writeDataSizeToSnapshot && canContinue && buff != null)
                        {
                            totalBytesRead = _snapshot.GetPacketDataOffset();
                            ClearSnapshotDataSize();
                        }
                        SetSnapshotStorage(null);
                    }
                    return result;
                }
            }

            if (buff == null)
            {
                buff = new byte[_longlenleft];
            }

            while (bytesLeft > 0)
            {
                int bytesToRead = (int)Math.Min(_longlenleft, (ulong)bytesLeft);
                if (buff.Length < (offset + bytesToRead))
                {
                    // Grow the array geometrically to avoid O(n^2) reallocations across PLP chunks.
                    int required = offset + bytesToRead;
                    int grown = buff.Length == 0 ? required : (int)Math.Min((long)Array.MaxLength, Math.Max((long)required, (long)buff.Length * 2));
                    byte[] newbuf = new byte[grown];
                    Buffer.BlockCopy(buff, 0, newbuf, 0, offset);
                    buff = newbuf;
                    newbuf = null;
                }

                TdsOperationStatus result = TryReadByteArray(buff.AsSpan(offset), bytesToRead, out int bytesRead);
                Debug.Assert(bytesRead <= bytesLeft, "Read more bytes than we needed");
                Debug.Assert((ulong)bytesRead <= _longlenleft, "Read more bytes than is available");

                bytesLeft -= bytesRead;
                offset += bytesRead;
                totalBytesRead += bytesRead;
                _longlenleft -= (ulong)bytesRead;
                if (result != TdsOperationStatus.Done)
                {
                    if (_snapshot != null)
                    {
                        if (compatibilityMode)
                        {
                            // legacy replay path perf optimization
                            // a partial read has happened so store the target buffer in the snapshot
                            // so it can be re-used when another packet arrives and we read again
                            SetSnapshotStorage(buff);
                        }
                        else if (canContinue)
                        {
                            // a partial read has happened so store the target buffer in the snapshot
                            // so it can be re-used when another packet arrives and we read again
                            SetSnapshotStorage(buff);
                            if (writeDataSizeToSnapshot)
                            {
                                AddSnapshotDataSize(bytesRead);
                            }
                        }
                    }
                    return result;
                }
                if (writeDataSizeToSnapshot && canContinue)
                {
                    AddSnapshotDataSize(bytesRead);
                }

                if (_longlenleft == 0)
                {
                    // Read the next chunk or cleanup state if hit the end
                    result = TryReadPlpLength(false, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        if (_snapshot != null)
                        {
                            if (compatibilityMode)
                            {
                                // a partial read has happened so store the target buffer in the snapshot
                                // so it can be re-used when another packet arrives and we read again
                                SetSnapshotStorage(buff);
                            }
                            else if (result == TdsOperationStatus.NeedMoreData)
                            {
                                SetSnapshotStorage(buff);
                                // data bytes read from the current packet must be 0 here so do not save the snapshot data size
                            }
                        }
                        return result;
                    }
                }

                AssertValidState();

                // Catch the point where we read the entire plp data stream and clean up state
                if (_longlenleft == 0)   // Data read complete
                {
                    break;
                }
            }

            if (canContinue)
            {
                SetSnapshotStorage(null);
                ClearSnapshotDataSize();
            }
            return TdsOperationStatus.Done;
        }
        /////////////////////////////////////////
        // Value Skip Logic                    //
        /////////////////////////////////////////

        // Reads bytes from the buffer but doesn't return them, in effect simply deleting them.
        // Does not handle plp fields, need to use SkipPlpBytesValue for those.
        // Does not handle null values or NBC bitmask, ensure the value is not null before calling this method
        internal TdsOperationStatus TrySkipLongBytes(long num)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            while (num > 0)
            {
                int cbSkip = (int)Math.Min(int.MaxValue, num);
                TdsOperationStatus result = TryReadByteArray(Span<byte>.Empty, cbSkip);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                num -= cbSkip;
            }

            return TdsOperationStatus.Done;
        }

        // Reads bytes from the buffer but doesn't return them, in effect simply deleting them.
        internal TdsOperationStatus TrySkipBytes(int num)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            return TryReadByteArray(Span<byte>.Empty, num);
        }

        //////////////////////////////////////////////
        // Statistics, Tracing, and related methods //
        //////////////////////////////////////////////

        private void SniReadStatisticsAndTracing()
        {
            SqlStatistics statistics = Parser.Statistics;
            if (statistics != null)
            {
                if (statistics.WaitForReply)
                {
                    statistics.SafeIncrement(ref statistics._serverRoundtrips);
                    statistics.ReleaseAndUpdateNetworkServerTimer();
                }

                statistics.SafeAdd(ref statistics._bytesReceived, _inBytesRead);
                statistics.SafeIncrement(ref statistics._buffersReceived);
            }
        }

        private void SniWriteStatisticsAndTracing()
        {
            SqlStatistics statistics = _parser.Statistics;
            if (statistics != null)
            {
                statistics.SafeIncrement(ref statistics._buffersSent);
                statistics.SafeAdd(ref statistics._bytesSent, _outBytesUsed);
                statistics.RequestNetworkServerTimer();
            }
        }

        [Conditional("DEBUG")]
        private void AssertValidState()
        {
            if (_inBytesUsed < 0 || _inBytesRead < 0)
            {
                Debug.Fail($"Invalid TDS Parser State: either _inBytesUsed or _inBytesRead is negative: {_inBytesUsed}, {_inBytesRead}");
            }
            else if (_inBytesUsed > _inBytesRead)
            {
                Debug.Fail($"Invalid TDS Parser State: _inBytesUsed > _inBytesRead: {_inBytesUsed} > {_inBytesRead}");
            }

            Debug.Assert(_inBytesPacket >= 0, "Packet must not be negative");
        }

        //////////////////////////////////////////////
        // Errors and Warnings                      //
        //////////////////////////////////////////////

        /// <summary>
        /// True if there is at least one error or warning (not counting the pre-attention errors\warnings)
        /// </summary>
        internal bool HasErrorOrWarning
        {
            get
            {
                return _hasErrorOrWarning;
            }
        }

        /// <summary>
        /// Adds an error to the error collection
        /// </summary>
        /// <param name="error"></param>
        internal void AddError(SqlError error)
        {
            Debug.Assert(error != null, "Trying to add a null error");

            // Switch to sync once we see an error
            _syncOverAsync = true;

            lock (_errorAndWarningsLock)
            {
                _hasErrorOrWarning = true;
                if (_errors == null)
                {
                    _errors = new SqlErrorCollection();
                }
                _errors.Add(error);
            }
        }

        /// <summary>
        /// Gets the number of errors currently in the error collection
        /// </summary>
        internal int ErrorCount
        {
            get
            {
                if (!_hasErrorOrWarning &&
                    Volatile.Read(ref _errors) == null &&
                    Volatile.Read(ref _warnings) == null)
                {
                    return 0;
                }
                int count = 0;
                lock (_errorAndWarningsLock)
                {
                    if (_errors != null)
                    {
                        count = _errors.Count;
                    }
                }
                return count;
            }
        }

        /// <summary>
        /// Adds an warning to the warning collection
        /// </summary>
        /// <param name="error"></param>
        internal void AddWarning(SqlError error)
        {
            Debug.Assert(error != null, "Trying to add a null error");

            // Switch to sync once we see a warning
            _syncOverAsync = true;

            lock (_errorAndWarningsLock)
            {
                _hasErrorOrWarning = true;
                if (_warnings == null)
                {
                    _warnings = new SqlErrorCollection();
                }
                _warnings.Add(error);
            }
        }

        /// <summary>
        /// Gets the number of warnings currently in the warning collection
        /// </summary>
        internal int WarningCount
        {
            get
            {
                if (!_hasErrorOrWarning && _warnings == null)
                {
                    return 0;
                }
                int count = 0;
                lock (_errorAndWarningsLock)
                {
                    if (_warnings != null)
                    {
                        count = _warnings.Count;
                    }
                }
                return count;
            }
        }

        internal int PreAttentionErrorCount
        {
            get
            {
                int count = 0;
                lock (_errorAndWarningsLock)
                {
                    if (_preAttentionErrors != null)
                    {
                        count = _preAttentionErrors.Count;
                    }
                }
                return count;
            }
        }

        /// <summary>
        /// Gets the number of errors currently in the pre-attention warning collection
        /// </summary>
        internal int PreAttentionWarningCount
        {
            get
            {
                int count = 0;
                lock (_errorAndWarningsLock)
                {
                    if (_preAttentionWarnings != null)
                    {
                        count = _preAttentionWarnings.Count;
                    }
                }
                return count;
            }
        }

        /// <summary>
        /// Gets the full list of errors and warnings (including the pre-attention ones), then wipes all error and warning lists
        /// </summary>
        /// <param name="broken">If true, the connection should be broken</param>
        /// <returns>An array containing all of the errors and warnings</returns>
        internal SqlErrorCollection GetFullErrorAndWarningCollection(out bool broken)
        {
            SqlErrorCollection allErrors = new SqlErrorCollection();
            broken = false;

            lock (_errorAndWarningsLock)
            {
                _hasErrorOrWarning = false;

                // Merge all error lists, then reset them
                AddErrorsToCollection(_errors, ref allErrors, ref broken);
                AddErrorsToCollection(_warnings, ref allErrors, ref broken);
                _errors = null;
                _warnings = null;

                // We also process the pre-attention error lists here since, if we are here and they are populated, then an error occurred while sending attention so we should show the errors now (otherwise they'd be lost)
                AddErrorsToCollection(_preAttentionErrors, ref allErrors, ref broken);
                AddErrorsToCollection(_preAttentionWarnings, ref allErrors, ref broken);
                _preAttentionErrors = null;
                _preAttentionWarnings = null;
            }

            return allErrors;
        }

        private void AddErrorsToCollection(SqlErrorCollection inCollection, ref SqlErrorCollection collectionToAddTo, ref bool broken)
        {
            if (inCollection != null)
            {
                foreach (SqlError error in inCollection)
                {
                    collectionToAddTo.Add(error);
                    broken |= (error.Class >= TdsEnums.FATAL_ERROR_CLASS);
                }
            }
        }

        /// <summary>
        /// Stores away current errors and warnings so that an attention can be processed
        /// </summary>
        internal void StoreErrorAndWarningForAttention()
        {
            lock (_errorAndWarningsLock)
            {
                Debug.Assert(_preAttentionErrors == null && _preAttentionWarnings == null, "Can't store errors for attention because there are already errors stored");

                _hasErrorOrWarning = false;

                _preAttentionErrors = _errors;
                _preAttentionWarnings = _warnings;

                _errors = null;
                _warnings = null;
            }
        }

        /// <summary>
        /// Restores errors and warnings that were stored in order to process an attention
        /// </summary>
        internal void RestoreErrorAndWarningAfterAttention()
        {
            lock (_errorAndWarningsLock)
            {
                Debug.Assert(_errors == null && _warnings == null, "Can't restore errors after attention because there are already other errors");

                _hasErrorOrWarning = (((_preAttentionErrors != null) && (_preAttentionErrors.Count > 0)) || ((_preAttentionWarnings != null) && (_preAttentionWarnings.Count > 0)));

                _errors = _preAttentionErrors;
                _warnings = _preAttentionWarnings;

                _preAttentionErrors = null;
                _preAttentionWarnings = null;
            }
        }

        /// <summary>
        /// Checks if an error is stored in _error and, if so, throws an error
        /// </summary>
        internal void CheckThrowSNIException()
        {
            if (HasErrorOrWarning)
            {
                ThrowExceptionAndWarning();
            }
        }

        private static void ReadAsyncCallbackComplete(object state)
        {
            TaskCompletionSource<object> source = (TaskCompletionSource<object>)state;
            source.TrySetResult(null);
        }

        /////////////////////////////////////////
        // Network/Packet Writing & Processing //
        /////////////////////////////////////////

        //
        // Takes a secure string and offsets and saves them for a write latter when the information is written out to SNI Packet
        //  This method is provided to better handle the life cycle of the clear text of the secure string
        //  This method also ensures that the clear text is not held in the unpined managed buffer so that it avoids getting moved around by CLR garbage collector
        //  TdsParserStaticMethods.EncryptPassword operation is also done in the unmanaged buffer for the clear text later
        //
        internal void WriteSecureString(SecureString secureString)
        {
            Debug.Assert(_securePasswords[0] == null || _securePasswords[1] == null, "There are more than two secure passwords");

            int index = _securePasswords[0] != null ? 1 : 0;

            _securePasswords[index] = secureString;
            _securePasswordOffsetsInBuffer[index] = _outBytesUsed;

            // loop through and write the entire array
            int lengthInBytes = secureString.Length * 2;

            // It is guaranteed both secure password and secure change password should fit into the first packet
            // Given current TDS format and implementation it is not possible that one of secure string is the last item and exactly fill up the output buffer
            //  if this ever happens and it is correct situation, the packet needs to be written out after _outBytesUsed is update
            Debug.Assert((_outBytesUsed + lengthInBytes) < _outBuff.Length, "Passwords cannot be split into two different packet or the last item which fully fill up _outBuff!!!");

            _outBytesUsed += lengthInBytes;
        }

        internal void ResetSecurePasswordsInformation()
        {
            for (int i = 0; i < _securePasswords.Length; ++i)
            {
                _securePasswords[i] = null;
                _securePasswordOffsetsInBuffer[i] = 0;
            }
        }

        public void WriteAsyncCallback(PacketHandle packet, uint sniError) =>
            WriteAsyncCallback(IntPtr.Zero, packet, sniError);

        public void WriteAsyncCallback(IntPtr key, PacketHandle packet, uint sniError)
        { // Key never used.
            RemovePacketFromPendingList(packet);
            try
            {
                if (sniError != TdsEnums.SNI_SUCCESS)
                {
                    SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.WriteAsyncCallback | Info | State Object Id {0}, Write async returned error code {1}", _objectID, (int)sniError);
                    try
                    {
                        AddError(_parser.ProcessSNIError(this));
                        ThrowExceptionAndWarning(asyncClose: true);
                    }
                    catch (Exception e)
                    {
                        TaskCompletionSource<object> writeCompletionSource = _writeCompletionSource;
                        if (writeCompletionSource != null)
                        {
                            writeCompletionSource.TrySetException(e);
                        }
                        else if (!_writeCompletion.TryCompleteException(e))
                        {
                            _delayedWriteAsyncCallbackException = e;

                            // Ensure that _delayedWriteAsyncCallbackException is set before checking _writeCompletionSource / _writeCompletion
                            Interlocked.MemoryBarrier();

                            // Double check that _writeCompletionSource or _writeCompletion hasn't been armed in the meantime
                            writeCompletionSource = _writeCompletionSource;
                            if (writeCompletionSource != null)
                            {
                                Exception delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
                                if (delayedException != null)
                                {
                                    writeCompletionSource.TrySetException(delayedException);
                                }
                            }
                            else if (_writeCompletion.TryCompleteException(e))
                            {
                                // _faultException is now recorded under _faultLock before clearing the delayed slot.
                                Interlocked.CompareExchange(ref _delayedWriteAsyncCallbackException, null, e);
                            }
                        }

                        return;
                    }
                }
                else
                {
                    _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                }
            }
            finally
            {
#if DEBUG
                if (SqlCommand.DebugForceAsyncWriteDelay > 0)
                {
                    new Timer(obj =>
                    {
                        Interlocked.Decrement(ref _asyncWriteCount);
                        TaskCompletionSource<object> writeCompletionSource = _writeCompletionSource;
                        if (_asyncWriteCount == 0 && writeCompletionSource != null)
                        {
                            writeCompletionSource.TrySetResult(null);
                        }
                    }, null, SqlCommand.DebugForceAsyncWriteDelay, Timeout.Infinite);
                }
                else
                {
#else
                {
#endif
                    int remainingWrites = Interlocked.Decrement(ref _asyncWriteCount);
                    if (remainingWrites == 0)
                    {
                        _writeWakeThreshold = 0;
                        TaskCompletionSource<object> completionSource0 = _writeCompletionSource;
                        if (completionSource0 != null)
                        {
                            completionSource0.TrySetResult(null);
                        }
                        else
                        {
                            _writeCompletion.CompleteSuccess();
                        }
                    }
                    else if (_writeCompletionSource == null)
                    {
                        int threshold = _writeWakeThreshold;
                        if (threshold > 0 && remainingWrites <= threshold)
                        {
                            _writeWakeThreshold = 0;
                            _writeCompletion.CompleteSuccess();
                        }
                    }
                }
            }
#if DEBUG
            if (SqlCommand.DebugForceAsyncWriteDelay > 0)
            {
                return;
            }
#endif
        }

        // Dumps contents of buffer to SNI for network write.
        internal Task WritePacket(byte flushMode, bool canAccumulate = false)
        {
            TdsParserState state = _parser.State;
            if ((state == TdsParserState.Closed) || (state == TdsParserState.Broken))
            {
                throw ADP.ClosedConnectionError();
            }

            if (
                // Suppress requests containing only headers after login. Before login completes,
                // these bytes belong to the login payload and must not be treated as ALL_HEADERS.
                state == TdsParserState.OpenLoggedIn
                    && !_bulkCopyOpperationInProgress // ignore the condition checking for bulk copy
                    && _outBytesUsed == (_outputHeaderLen +
                    BinaryPrimitives.ReadInt32LittleEndian(_outBuff.AsSpan(_outputHeaderLen)))
                    && _outputPacketCount == 0
                    || _outBytesUsed == _outputHeaderLen
                    && _outputPacketCount == 0)
            {
                return null;
            }

            byte status;
            byte packetNumber = _outputPacketNumber;

            // Set Status byte based whether this is end of message or not
            bool willCancel = (_cancelled) && (_parser._asyncWrite);
            if (willCancel)
            {
                status = TdsEnums.ST_EOM | TdsEnums.ST_IGNORE;
                ResetPacketCounters();
            }
            else if (TdsEnums.HARDFLUSH == flushMode)
            {
                status = TdsEnums.ST_EOM;
                ResetPacketCounters();
            }
            else if (TdsEnums.SOFTFLUSH == flushMode)
            {
                status = TdsEnums.ST_BATCH;
                _outputPacketNumber++;
                _outputPacketCount++;
            }
            else
            {
                status = TdsEnums.ST_EOM;
                Debug.Fail($"Unexpected argument {flushMode,-2:x2} to WritePacket");
            }

            _outBuff[0] = _outputMessageType;         // Message Type
            _outBuff[1] = status;
            _outBuff[2] = (byte)(_outBytesUsed >> 8); // length - upper byte
            _outBuff[3] = (byte)(_outBytesUsed & 0xff); // length - lower byte
            _outBuff[4] = 0;                          // channel
            _outBuff[5] = 0;
            _outBuff[6] = packetNumber;               // packet
            _outBuff[7] = 0;                          // window

            Task task = null;
            _parser.CheckResetConnection(this);       // HAS SIDE EFFECTS - re-org at a later time if possible

            task = WriteSni(canAccumulate);
            AssertValidState();

            if (willCancel)
            {
                // If we have been canceled, then ensure that we write the ATTN packet as well
                task = AsyncHelper.CreateContinuationTask(task, CancelWritePacket);
            }

            return task;
        }

        private Task SNIWritePacket(PacketHandle packet, out uint sniError, bool canAccumulate, bool callerHasConnectionLock, bool asyncClose = false)
        {
            // Check for a stored exception
            Exception delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                throw delayedException;
            }

            Task task = null;
            _writeCompletionSource = null;
            PacketHandle packetPointer = EmptyReadPacket;
            bool sync = !_parser._asyncWrite;
            if (sync && _asyncWriteCount > 0)
            { // for example, SendAttention while there are writes pending
                Task waitForWrites = WaitForAccumulatedWrites();
                if (waitForWrites != null)
                {
                    try
                    {
                        waitForWrites.Wait();
                    }
                    catch (AggregateException ae)
                    {
                        throw ae.InnerException;
                    }
                }
                Debug.Assert(_asyncWriteCount == 0, "All async write should be finished");
            }
            if (!sync)
            {
                // Add packet to the pending list (since the callback can happen any time after we call SNIWritePacket)
                packetPointer = AddPacketToPendingList(packet);
            }

            // Async operation completion may be delayed (success pending).
            sniError = WritePacket(packet, sync);

            if (sniError == TdsEnums.SNI_SUCCESS_IO_PENDING)
            {
                Debug.Assert(!sync, "Completion should be handled in SniManagedWrapper");
                Interlocked.Increment(ref _asyncWriteCount);
                Debug.Assert(_asyncWriteCount >= 0);
                if (!canAccumulate)
                {
                    // Create completion source (for callback to complete)
                    _writeCompletionSource = _parser.MARSOn
                ? new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously)
                : new TaskCompletionSource<object>();
                    task = _writeCompletionSource.Task;

                    // Ensure that setting _writeCompletionSource completes before checking _delayedWriteAsyncCallbackException
                    Interlocked.MemoryBarrier();

                    // Check for a stored exception
                    delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
                    if (delayedException != null)
                    {
                        throw delayedException;
                    }

                    // If there are no outstanding writes, see if we can shortcut and return null
                    if ((_asyncWriteCount == 0) && ((!task.IsCompleted) || (task.Exception == null)))
                    {
                        task = null;
                    }
                }
            }
#if DEBUG
            else if (!sync && !canAccumulate && SqlCommand.DebugForceAsyncWriteDelay > 0)
            {
                // Executed synchronously - callback will not be called
                TaskCompletionSource<object> completion = new TaskCompletionSource<object>();
                uint error = sniError;
                new Timer(obj =>
                {
                    try
                    {
                        if (_parser.MARSOn)
                        { // Only take reset lock on MARS.
                            CheckSetResetConnectionState(error, CallbackType.Write);
                        }

                        if (error != TdsEnums.SNI_SUCCESS)
                        {
                            SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.SNIWritePacket | Info | State Object Id {0}, Write async returned error code {1}", _objectID, (int)error);
                            AddError(_parser.ProcessSNIError(this));
                            ThrowExceptionAndWarning(false, asyncClose);
                        }
                        AssertValidState();
                        completion.SetResult(null);
                    }
                    catch (Exception e)
                    {
                        completion.SetException(e);
                    }
                }, null, SqlCommand.DebugForceAsyncWriteDelay, Timeout.Infinite);
                task = completion.Task;
            }
#endif
            else
            {
                if (_parser.MARSOn)
                { // Only take reset lock on MARS.
                    CheckSetResetConnectionState(sniError, CallbackType.Write);
                }

                if (sniError == TdsEnums.SNI_SUCCESS)
                {
                    _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;

                    if (!sync)
                    {
                        // Since there will be no callback, remove the packet from the pending list
                        Debug.Assert(IsValidPacket(packetPointer), "Packet added to list has an invalid pointer, can not remove from pending list");
                        RemovePacketFromPendingList(packetPointer);
                        if (LocalAppContextSwitches.UseManagedNetworking && !IsPacketEmpty(packetPointer))
                        {
                            ReleasePacket(packetPointer);
                        }
                        if (!canAccumulate && _asyncWriteCount > 0)
                        {
                            task = WaitForAccumulatedWrites();
                        }
                    }
                }
                else
                {
                    SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.SNIWritePacket | Info | State Object Id {0}, Write async returned error code {1}", _objectID, (int)sniError);
                    AddError(_parser.ProcessSNIError(this));
                    ThrowExceptionAndWarning(callerHasConnectionLock, asyncClose);
                }
                AssertValidState();
            }
            return task;
        }

        internal void WriteDirectAsyncCallback(byte[] buffer, uint sniError)
        {
            ReturnSpareOutBuffer(buffer);
            WriteAsyncCallback(IntPtr.Zero, EmptyReadPacket, sniError);
        }

        private Task SNIWriteDirect(bool canAccumulate, out uint sniError, bool callerHasConnectionLock, bool asyncClose = false)
        {
            Exception delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                throw delayedException;
            }

            Task task = null;
            _writeCompletionSource = null;
            bool sync = !_parser._asyncWrite;
            if (sync && _asyncWriteCount > 0)
            {
                Task waitForWrites = WaitForAccumulatedWrites();
                if (waitForWrites != null)
                {
                    try
                    {
                        waitForWrites.Wait();
                    }
                    catch (AggregateException ae)
                    {
                        throw ae.InnerException;
                    }
                }
                Debug.Assert(_asyncWriteCount == 0, "All async write should be finished");
            }

            if (sync)
            {
                sniError = WritePacketDirect(_outBuff.AsSpan(0, _outBytesUsed));
            }
            else
            {
                Interlocked.Increment(ref _asyncWriteCount);
                sniError = WritePacketAsyncDirect(_outBuff, _outBytesUsed);
                if (sniError != TdsEnums.SNI_SUCCESS_IO_PENDING)
                {
                    Interlocked.Decrement(ref _asyncWriteCount);
                }
            }

            if (sniError == TdsEnums.SNI_SUCCESS_IO_PENDING)
            {
                Debug.Assert(!sync, "Completion should be handled in SniManagedWrapper");
                _outBuff = RentSpareOutBuffer(_outBuff.Length);
                Debug.Assert(_asyncWriteCount >= 0);
                if (!canAccumulate)
                {
                    _writeCompletionSource = _parser.MARSOn
                ? new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously)
                : new TaskCompletionSource<object>();
                    task = _writeCompletionSource.Task;

                    Interlocked.MemoryBarrier();

                    delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
                    if (delayedException != null)
                    {
                        throw delayedException;
                    }

                    if ((_asyncWriteCount == 0) && ((!task.IsCompleted) || (task.Exception == null)))
                    {
                        task = null;
                    }
                }
            }
#if DEBUG
            else if (!sync && !canAccumulate && SqlCommand.DebugForceAsyncWriteDelay > 0)
            {
                TaskCompletionSource<object> completion = new TaskCompletionSource<object>();
                uint error = sniError;
                new Timer(obj =>
                {
                    try
                    {
                        if (error != TdsEnums.SNI_SUCCESS)
                        {
                            SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.SNIWritePacket | Info | State Object Id {0}, Write async returned error code {1}", _objectID, (int)error);
                            AddError(_parser.ProcessSNIError(this));
                            ThrowExceptionAndWarning(false, asyncClose);
                        }
                        AssertValidState();
                        completion.SetResult(null);
                    }
                    catch (Exception e)
                    {
                        completion.SetException(e);
                    }
                }, null, SqlCommand.DebugForceAsyncWriteDelay, Timeout.Infinite);
                task = completion.Task;
            }
#endif
            else
            {
                if (sniError == TdsEnums.SNI_SUCCESS)
                {
                    _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                    if (!sync && !canAccumulate && _asyncWriteCount > 0)
                    {
                        task = WaitForAccumulatedWrites();
                    }
                }
                else
                {
                    SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.SNIWritePacket | Info | State Object Id {0}, Write async returned error code {1}", _objectID, (int)sniError);
                    AddError(_parser.ProcessSNIError(this));
                    ThrowExceptionAndWarning(callerHasConnectionLock, asyncClose);
                }
                AssertValidState();
            }

            return task;
        }

        private Task WriteSni(bool canAccumulate)
        {
            Debug.Assert(Parser.Connection._parserLock.ThreadMayHaveLock, "Thread is writing without taking the connection lock");
            bool mustClearBuffer = TrySetBufferSecureStrings();
            Task task;

            if (!mustClearBuffer && _parser.State == TdsParserState.OpenLoggedIn && !_parser.MARSOn && SupportsDirectIo)
            {
                task = SNIWriteDirect(canAccumulate, out _, callerHasConnectionLock: true);
            }
            else
            {
                // Prepare packet, and write to packet.
                PacketHandle packet = GetResetWritePacket(_outBytesUsed);
                if (mustClearBuffer || _parser.State == TdsParserState.OpenNotLoggedIn)
                {
                    SetPacketClearOnRelease(packet);
                }

                SetPacketData(packet, _outBuff, _outBytesUsed);
                if (mustClearBuffer)
                {
                    _outBuff.AsSpan(0, _outBytesUsed).Clear();
                }

                task = SNIWritePacket(packet, out _, canAccumulate, callerHasConnectionLock: true);
            }

            // Check to see if the timeout has occurred.  This time out code is special case code to allow BCP writes to timeout. Eventually we should make all writes timeout.
            if (_bulkCopyOpperationInProgress && 0 == GetTimeoutRemaining())
            {
                _parser.Connection.ThreadHasParserLockForClose = true;
                try
                {
                    Debug.Assert(_parser.Connection != null, "SqlConnectionInternalTds handler can not be null at this point.");
                    AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, 0x00, TdsEnums.MIN_ERROR_CLASS, _parser.Server, _parser.Connection.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));
                    _bulkCopyWriteTimeout = true;
                    SendAttention();
                    _parser.ProcessPendingAck(this);
                    ThrowExceptionAndWarning();
                }
                finally
                {
                    _parser.Connection.ThreadHasParserLockForClose = false;
                }
            }

            // Special case logic for encryption removal.
            if (_parser.State == TdsParserState.OpenNotLoggedIn &&
                (_parser.EncryptionOptions & EncryptionOptions.OPTIONS_MASK) == EncryptionOptions.LOGIN)
            {
                // If no error occurred, and we are Open but not logged in, and
                // our encryptionOption state is login, remove the SSL Provider.
                // We only need encrypt the very first packet of the login message to the server.

                // We wanted to encrypt entire login channel, but there is
                // currently no mechanism to communicate this.  Removing encryption post 1st packet
                // is a hard-coded agreement between client and server.  We need some mechanism or
                // common change to be able to make this change in a non-breaking fashion.
                _parser.RemoveEncryption();                        // Remove the SSL Provider.
                _parser.EncryptionOptions = EncryptionOptions.OFF | (_parser.EncryptionOptions & ~EncryptionOptions.OPTIONS_MASK); // Turn encryption off.

                // Since this packet was associated with encryption, dispose and re-create.
                ClearAllWritePackets();
            }

            SniWriteStatisticsAndTracing();

            ResetBuffer();

            AssertValidState();
            return task;
        }

        internal Task WaitForAccumulatedWrites()
        {
            // Checked for stored exceptions
            Exception delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                throw delayedException;
            }
#pragma warning restore 420

            if (_asyncWriteCount == 0)
            {
                return null;
            }

            _writeCompletionSource = _parser.MARSOn
                ? new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously)
                : new TaskCompletionSource<object>();
            Task task = _writeCompletionSource.Task;

            // Ensure that _writeCompletionSource is set before checking state
            Interlocked.MemoryBarrier();

            // Now that we have set _writeCompletionSource, check if parser is closed or broken
            if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
            {
                throw ADP.ClosedConnectionError();
            }

            // Check for stored exceptions
            delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                throw delayedException;
            }

            // If there are no outstanding writes, see if we can shortcut and return null
            if ((_asyncWriteCount == 0) && ((!task.IsCompleted) || (task.Exception == null)))
            {
                task = null;
            }

            return task;
        }

        internal int AsyncWriteCount => _asyncWriteCount;

        internal ValueTask<bool> WaitForWriteWindowValueTask(int maxInFlight, int resumeAt)
        {
            if (_delayedWriteAsyncCallbackException != null)
            {
                Exception delayed = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
                if (delayed != null)
                {
                    return ValueTask.FromException<bool>(delayed);
                }
            }

            if (_asyncWriteCount < maxInFlight)
            {
                return new ValueTask<bool>(true);
            }

            _writeWakeThreshold = resumeAt;
            ValueTask<bool> vt = _writeCompletion.Arm(runContinuationsAsynchronously: _parser.MARSOn);
            Interlocked.MemoryBarrier();

            Exception delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                _writeWakeThreshold = 0;
                _writeCompletion.TryDisarmOrGetFault(out _);
                return ValueTask.FromException<bool>(delayedException);
            }

            int remainingWrites = _asyncWriteCount;
            if (remainingWrites == 0)
            {
                _writeWakeThreshold = 0;
                if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    _writeCompletion.TryDisarmOrGetFault(out Exception fault);
                    Exception writeException = fault
                        ?? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                        ?? ADP.ClosedConnectionError();
                    return ValueTask.FromException<bool>(writeException);
                }

                _writeCompletion.CompleteSuccess();
            }
            else if (remainingWrites <= resumeAt && _parser.State != TdsParserState.Closed && _parser.State != TdsParserState.Broken)
            {
                _writeWakeThreshold = 0;
                _writeCompletion.CompleteSuccess();
            }

            return vt;
        }

        internal ValueTask<bool> WaitForAccumulatedWritesValueTask()
        {
            Exception delayedException = _delayedWriteAsyncCallbackException != null
                ? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                : null;
            if (delayedException != null)
            {
                return ValueTask.FromException<bool>(delayedException);
            }

            if (_asyncWriteCount == 0)
            {
                return new ValueTask<bool>(true);
            }

            _writeWakeThreshold = 0;
            ValueTask<bool> vt = _writeCompletion.Arm(runContinuationsAsynchronously: _parser.MARSOn);
            Interlocked.MemoryBarrier();

            delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                _writeCompletion.TryDisarmOrGetFault(out _);
                return ValueTask.FromException<bool>(delayedException);
            }

            if (_asyncWriteCount == 0)
            {
                if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    _writeCompletion.TryDisarmOrGetFault(out Exception fault);
                    Exception writeException = fault
                        ?? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                        ?? ADP.ClosedConnectionError();
                    return ValueTask.FromException<bool>(writeException);
                }

                _writeCompletion.CompleteSuccess();
            }

            return vt;
        }

        internal ValueTask<bool> WritePacketValueTaskAsync(byte flushMode, bool canAccumulate = false)
        {
            if (_parser._asyncWrite && _parser.State == TdsParserState.OpenLoggedIn && !_parser.MARSOn && SupportsDirectIo && !_cancelled)
            {
                if (_outBytesUsed == (_outputHeaderLen + BinaryPrimitives.ReadInt32LittleEndian(_outBuff.AsSpan(_outputHeaderLen)))
                    && _outputPacketCount == 0
                    && !_bulkCopyOpperationInProgress
                    || _outBytesUsed == _outputHeaderLen && _outputPacketCount == 0)
                {
                    return new ValueTask<bool>(true);
                }

                if (!TrySetBufferSecureStrings())
                {
                    byte status;
                    byte packetNumber = _outputPacketNumber;
                    if (TdsEnums.HARDFLUSH == flushMode)
                    {
                        status = TdsEnums.ST_EOM;
                        ResetPacketCounters();
                    }
                    else
                    {
                        status = TdsEnums.ST_BATCH;
                        _outputPacketNumber++;
                        _outputPacketCount++;
                    }

                    _outBuff[0] = _outputMessageType;
                    _outBuff[1] = status;
                    _outBuff[2] = (byte)(_outBytesUsed >> 8);
                    _outBuff[3] = (byte)(_outBytesUsed & 0xff);
                    _outBuff[4] = 0;
                    _outBuff[5] = 0;
                    _outBuff[6] = packetNumber;
                    _outBuff[7] = 0;

                    _parser.CheckResetConnection(this);
                    return WriteSniDirectValueTaskAsync(canAccumulate);
                }
            }

            Task t = WritePacket(flushMode, canAccumulate);
            return t == null ? new ValueTask<bool>(true) : AwaitWriteTaskAsValueTask(t);
        }

        private void CheckBulkCopyWriteTimeout()
        {
            if (_bulkCopyOpperationInProgress && 0 == GetTimeoutRemaining())
            {
                _parser.Connection.ThreadHasParserLockForClose = true;
                try
                {
                    Debug.Assert(_parser.Connection != null, "SqlConnectionInternalTds handler can not be null at this point.");
                    AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, 0x00, TdsEnums.MIN_ERROR_CLASS, _parser.Server, _parser.Connection.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));
                    _bulkCopyWriteTimeout = true;
                    SendAttention();
                    _parser.ProcessPendingAck(this);
                    ThrowExceptionAndWarning();
                }
                finally
                {
                    _parser.Connection.ThreadHasParserLockForClose = false;
                }
            }
        }

        private ValueTask<bool> WriteSniDirectValueTaskAsync(bool canAccumulate)
        {
            Exception delayedException = _delayedWriteAsyncCallbackException != null
                ? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                : null;
            if (delayedException != null)
            {
                throw delayedException;
            }

            CheckBulkCopyWriteTimeout();

            _writeCompletionSource = null;

            // Increment before initiating async direct write to avoid race if callback fires immediately.
            byte[] buffToSend = _outBuff;
            int bytesToSend = _outBytesUsed;
            Interlocked.Increment(ref _asyncWriteCount);
            uint sniError = WritePacketAsyncDirect(buffToSend, bytesToSend);
            if (sniError == TdsEnums.SNI_SUCCESS_IO_PENDING)
            {
                _outBuff = RentSpareOutBuffer(buffToSend.Length);
                SniWriteStatisticsAndTracing();
                ResetBuffer();
                AssertValidState();
                CheckBulkCopyWriteTimeout();
                if (canAccumulate)
                {
                    return new ValueTask<bool>(true);
                }

                _writeWakeThreshold = 0;
                ValueTask<bool> vt = _writeCompletion.Arm(runContinuationsAsynchronously: _parser.MARSOn);
                Interlocked.MemoryBarrier();

                delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
                if (delayedException != null)
                {
                    _writeCompletion.TryDisarmOrGetFault(out _);
                    throw delayedException;
                }

                if (_asyncWriteCount == 0)
                {
                    if (_parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken)
                    {
                        _writeCompletion.TryDisarmOrGetFault(out Exception fault);
                        throw fault
                            ?? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                            ?? ADP.ClosedConnectionError();
                    }

                    _writeCompletion.CompleteSuccess();
                }

                return vt;
            }

            int remaining = Interlocked.Decrement(ref _asyncWriteCount);
            if (sniError == TdsEnums.SNI_SUCCESS)
            {
                _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                SniWriteStatisticsAndTracing();
                ResetBuffer();
                AssertValidState();
                CheckBulkCopyWriteTimeout();
                if (!canAccumulate && remaining > 0)
                {
                    return WaitForAccumulatedWritesValueTask();
                }
                return new ValueTask<bool>(true);
            }

            AddError(_parser.ProcessSNIError(this));
            ThrowExceptionAndWarning(callerHasConnectionLock: true, asyncClose: false);
            return new ValueTask<bool>(true);
        }

        internal ValueTask<bool> WriteByteArrayValueTaskAsync(byte[] b, int len, int offsetBuffer, bool canAccumulate = true)
        {
            if (!_parser._asyncWrite)
            {
                WriteByteArray(b, len, offsetBuffer, canAccumulate);
                return new ValueTask<bool>(true);
            }

            int remaining = len;
            int offset = offsetBuffer;
            int room = _outBuff.Length - _outBytesUsed;
            if (remaining <= room)
            {
                Buffer.BlockCopy(b, offset, _outBuff, _outBytesUsed, remaining);
                _outBytesUsed += remaining;
                return new ValueTask<bool>(true);
            }

            return WriteByteArrayValueTaskSlowAsync(b, remaining, offset, canAccumulate);
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> WriteByteArrayValueTaskSlowAsync(byte[] b, int len, int offset, bool canAccumulate)
        {
            while (len > 0)
            {
                int room = _outBuff.Length - _outBytesUsed;
                if (len <= room)
                {
                    Buffer.BlockCopy(b, offset, _outBuff, _outBytesUsed, len);
                    _outBytesUsed += len;
                    break;
                }

                Buffer.BlockCopy(b, offset, _outBuff, _outBytesUsed, room);
                offset += room;
                _outBytesUsed += room;
                len -= room;

                // Sliding-window pipeline: keep up to 4 packets in flight, resume at 2.
                if (canAccumulate)
                {
                    await WritePacketValueTaskAsync(TdsEnums.SOFTFLUSH, canAccumulate: true).ConfigureAwait(false);
                    if (_asyncWriteCount >= 4)
                    {
                        await WaitForWriteWindowValueTask(4, 2).ConfigureAwait(false);
                    }
                }
                else
                {
                    await WritePacketValueTaskAsync(TdsEnums.SOFTFLUSH, canAccumulate: false).ConfigureAwait(false);
                }
            }

            return true;
        }

        internal ValueTask<bool> WriteStringUtf16ValueTaskAsync(string value, bool canAccumulate = true)
        {
            if (value.Length == 0)
            {
                return new ValueTask<bool>(true);
            }

            if (!_parser._asyncWrite)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(value.AsSpan());
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int room = _outBuff.Length - _outBytesUsed;
                    int toCopy = Math.Min(bytes.Length - offset, room);
                    bytes.Slice(offset, toCopy).CopyTo(_outBuff.AsSpan(_outBytesUsed, toCopy));
                    _outBytesUsed += toCopy;
                    offset += toCopy;
                    if (offset < bytes.Length)
                    {
                        WritePacket(TdsEnums.SOFTFLUSH, canAccumulate);
                    }
                }
                return new ValueTask<bool>(true);
            }

            int byteLen = value.Length * 2;
            int avail = _outBuff.Length - _outBytesUsed;
            if (byteLen <= avail)
            {
                MemoryMarshal.AsBytes(value.AsSpan()).CopyTo(_outBuff.AsSpan(_outBytesUsed, byteLen));
                _outBytesUsed += byteLen;
                return new ValueTask<bool>(true);
            }

            return WriteStringUtf16ValueTaskSlowAsync(value, canAccumulate);
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> WriteStringUtf16ValueTaskSlowAsync(string value, bool canAccumulate)
        {
            int byteOffset = 0;
            int totalBytes = value.Length * 2;
            while (byteOffset < totalBytes)
            {
                int room = _outBuff.Length - _outBytesUsed;
                int toCopy = Math.Min(totalBytes - byteOffset, room);
                MemoryMarshal.AsBytes(value.AsSpan()).Slice(byteOffset, toCopy).CopyTo(_outBuff.AsSpan(_outBytesUsed, toCopy));
                _outBytesUsed += toCopy;
                byteOffset += toCopy;
                if (byteOffset < totalBytes)
                {
                    if (canAccumulate)
                    {
                        await WritePacketValueTaskAsync(TdsEnums.SOFTFLUSH, canAccumulate: true).ConfigureAwait(false);
                        if (_asyncWriteCount >= 4)
                        {
                            await WaitForWriteWindowValueTask(4, 2).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await WritePacketValueTaskAsync(TdsEnums.SOFTFLUSH, canAccumulate: false).ConfigureAwait(false);
                    }
                }
            }

            return true;
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<bool> AwaitWriteTaskAsValueTask(Task t)
        {
            await t.ConfigureAwait(false);
            return true;
        }

        // Takes in a single byte and writes it to the buffer.  If the buffer is full, it is flushed
        // and then the buffer is re-initialized in flush() and then the byte is put in the buffer.
        internal void WriteByte(byte b)
        {
            Debug.Assert(_outBytesUsed <= _outBuff.Length, "ERROR - TDSParser: _outBytesUsed > _outBuff.Length");

            // check to make sure we haven't used the full amount of space available in the buffer, if so, flush it
            if (_outBytesUsed == _outBuff.Length)
            {
                WritePacket(TdsEnums.SOFTFLUSH, canAccumulate: true);
            }
            // set byte in buffer and increment the counter for number of bytes used in the out buffer
            _outBuff[_outBytesUsed++] = b;
        }

        private void CancelWritePacket()
        {
            Debug.Assert(_cancelled, "Should not call CancelWritePacket if _cancelled is not set");

            _parser.Connection.ThreadHasParserLockForClose = true;      // In case of error, let the connection know that we are holding the lock
            try
            {
                // Send the attention and wait for the ATTN_ACK
                SendAttention();
                ResetCancelAndProcessAttention();

                // Let the caller know that we've given up
                throw SQL.OperationCancelled();
            }
            finally
            {
                _parser.Connection.ThreadHasParserLockForClose = false;
            }
        }

        // Sends an attention signal - executing thread will consume attn.
        internal void SendAttention(bool mustTakeWriteLock = false, bool asyncClose = false)
        {
            if (!_attentionSent)
            {
                // Dumps contents of buffer to OOB write (currently only used for
                // attentions.  There is no body for this message
                // Doesn't touch this._outBytesUsed
                if (_parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken)
                {
                    return;
                }

                PacketHandle attnPacket = CreateAndSetAttentionPacket();

                try
                {
                    // Dev11 #344723: SqlClient stress test suspends System_Data!Tcp::ReadSync via a call to SqlDataReader::Close
                    // Set _attentionSending to true before sending attention and reset after setting _attentionSent
                    // This prevents a race condition between receiving the attention ACK and setting _attentionSent
                    _attentionSending = true;
#if DEBUG
                    if (!s_skipSendAttention)
                    {
#endif
                    // Take lock and send attention
                    bool releaseLock = false;
                    if ((mustTakeWriteLock) && (!_parser.Connection.ThreadHasParserLockForClose))
                    {
                        releaseLock = true;
                        _parser.Connection._parserLock.Wait(canReleaseFromAnyThread: false);
                        _parser.Connection.ThreadHasParserLockForClose = true;
                    }
                    try
                    {
                        // Check again (just in case the connection was closed while we were waiting)
                        if (_parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken)
                        {
                            return;
                        }

                        _parser._asyncWrite = false; // stop async write
                        SNIWritePacket(attnPacket, out _, canAccumulate: false, callerHasConnectionLock: false, asyncClose);
                        SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.SendAttention | Info | State Object Id {0}, Sent Attention.", _objectID);
                    }
                    finally
                    {
                        if (releaseLock)
                        {
                            _parser.Connection.ThreadHasParserLockForClose = false;
                            _parser.Connection._parserLock.Release();
                        }
                    }
#if DEBUG
                    }
#endif

                    SetTimeoutSeconds(AttentionTimeoutSeconds); // Initialize new attention timeout of 5 seconds.
                    _attentionSent = true;
                }
                finally
                {
                    _attentionSending = false;
                }

                SqlClientEventSource.Log.TryAdvancedTraceBinEvent("TdsParserStateObject.SendAttention | INFO | ADV | State Object Id {0}, Packet sent. Out Buffer: {1}, Out Bytes Used: {2}", _objectID, _outBuff, _outBytesUsed);
                SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.SendAttention | Info | State Object Id {0}, Attention sent to the server.", _objectID);

                AssertValidState();
            }
        }

        /////////////////////////////////////////
        // Network/Packet Reading & Processing //
        /////////////////////////////////////////

#if DEBUG
        private string _lastStack;
#endif

        internal TdsOperationStatus TryReadNetworkPacket()
        {
#if DEBUG
            // Teardown can invalidate the reader's buffered-data estimate before this call.
            Debug.Assert(!_shouldHaveEnoughData || _attentionSent ||
                _parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken,
                "Caller said there should be enough data, but we are currently reading a packet");
#endif
            TdsOperationStatus result = TdsOperationStatus.InvalidData;
            if (_snapshot != null)
            {
                if (_snapshotStatus != SnapshotStatus.NotActive)
                {
#if DEBUG
                    string stackTrace = null;
                    if (s_checkNetworkPacketRetryStacks)
                    {
                        // in debug builds stack traces contain line numbers so if we want to be
                        // able to compare the stack traces they must all be created in the same
                        // location in the code
                        stackTrace = Environment.StackTrace;
                    }
#endif
                    bool capturedAsContinue = false;
                    if (_snapshotStatus == SnapshotStatus.ReplayRunning || _snapshotStatus == SnapshotStatus.ReplayStarting)
                    {
                        if (_bTmpRead == 0 && _partialHeaderBytesRead == 0 && _longlenleft == 0 && _snapshot.ContinueEnabled)
                        {
                            // no temp between packets
                            // mark this point as continue-able
                            _snapshot.CaptureAsContinue(this);
                            capturedAsContinue = true;
                        }
                    }

                    if (_snapshot.MoveNext())
                    {
#if DEBUG
                        if (s_checkNetworkPacketRetryStacks)
                        {
                            _snapshot.CheckStack(stackTrace);
                        }
#endif
                        return TdsOperationStatus.Done;
                    }
                    else
                    {
#if DEBUG
                        if (s_checkNetworkPacketRetryStacks)
                        {
                            _lastStack = stackTrace;
                        }
#endif
                        if (_bTmpRead == 0 && _partialHeaderBytesRead == 0 && _longlenleft == 0 && _snapshot.ContinueEnabled && !capturedAsContinue)
                        {
                            // no temp between packets
                            // mark this point as continue-able
                            _snapshot.CaptureAsContinue(this);
                            capturedAsContinue = true;
                        }
                    }
                }

                // previous buffer is in snapshot
                NewBuffer(_packetSize);
                result = TdsOperationStatus.NeedMoreData;
            }

            if (result == TdsOperationStatus.InvalidData && PartialPacket != null && !PartialPacket.ContainsCompletePacket)
            {
                result = TdsOperationStatus.NeedMoreData;
            }

            if (_syncOverAsync)
            {
                ReadSniSyncOverAsync();
                while (_inBytesRead == 0)
                {
                    // a partial packet must have taken the packet data so we
                    // need to read more data to complete the packet, but we
                    // can't return NeedMoreData in sync mode so we have to
                    // spin fetching more data here until we have something
                    // that the caller can read
                    ReadSniSyncOverAsync();
                }
                return TdsOperationStatus.Done;
            }

            ISniReadCompletion directCompletion = _directReadCompletion;
            if (directCompletion != null)
            {
                bool syncDone = TryReadSni(directCompletion);
                if (syncDone)
                {
                    while (_inBytesRead == 0 && !_hasErrorOrWarning && _parser.State != TdsParserState.Broken && _parser.State != TdsParserState.Closed)
                    {
                        syncDone = TryReadSni(directCompletion);
                        if (!syncDone)
                        {
                            break;
                        }
                    }
                    if (syncDone)
                    {
                        _directReadCompletedSync = true;
                    }
                }
#if DEBUG
                if (s_failAsyncPends)
                {
                    throw new InvalidOperationException(StringsHelper.GetString(Strings.SQL_FailAsyncPendsEnabled));
                }
                if (s_forceSyncOverAsyncAfterFirstPend)
                {
                    _syncOverAsync = true;
                }
#endif
                Debug.Assert((_snapshot != null) ^ _asyncReadWithoutSnapshot, "Must have either _snapshot set up or _asyncReadWithoutSnapshot enabled (but not both) to pend a read");
                return result;
            }

            ReadSni(new TaskCompletionSource<object>());

#if DEBUG
            if (s_failAsyncPends)
            {
                throw new InvalidOperationException(StringsHelper.GetString(Strings.SQL_FailAsyncPendsEnabled));
            }
            if (s_forceSyncOverAsyncAfterFirstPend)
            {
                _syncOverAsync = true;
            }
#endif
            Debug.Assert((_snapshot != null) ^ _asyncReadWithoutSnapshot, "Must have either _snapshot set up or _asyncReadWithoutSnapshot enabled (but not both) to pend a read");

            return result;
        }

        internal void PrepareReplaySnapshot()
        {
            _networkPacketTaskSource = null;
            if (!_snapshot.MoveToContinue())
            {
                _snapshot.MoveToStart();
            }
        }

        private void ProcessDirectSniPacket(byte[] directBuffer, int bytesRead, uint error)
        {
            if (error != 0)
            {
                if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    return;
                }

                AddError(_parser.ProcessSNIError(this));
                AssertValidState();
            }
            else
            {
                if (_inBuff.Length < bytesRead)
                {
                    Debug.Assert(true, "Unexpected dataSize on Read");
                    throw SQL.InvalidInternalPacketSize(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage));
                }

                if (directBuffer != null && !ReferenceEquals(directBuffer, _inBuff) && bytesRead > 0)
                {
                    directBuffer.AsSpan(0, bytesRead).CopyTo(_inBuff);
                }

                _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                _inBytesRead = bytesRead;
                _inBytesUsed = 0;

                if (_snapshot != null)
                {
                    _snapshot.AppendPacketData(_inBuff, _inBytesRead);
                    if (_snapshotStatus != SnapshotStatus.NotActive)
                    {
                        _snapshot.MoveNext();
#if DEBUG
                        _snapshot.AssertCurrent();
#endif
                    }
                }

                SniReadStatisticsAndTracing();
                SqlClientEventSource.Log.TryAdvancedTraceBinEvent("TdsParser.ReadNetworkPacketAsyncCallback | INFO | ADV | State Object Id {0}, Packet read. In Buffer: {1}, In Bytes Read: {2}", ObjectID, _inBuff, _inBytesRead);

                AssertValidState();
            }
        }

        internal void ReadSniSyncOverAsync()
        {
            if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
            {
                throw ADP.ClosedConnectionError();
            }

            PacketHandle readPacket = default;
            bool readFromNetwork = !PartialPacketContainsCompletePacket();
            bool useDirectRead = readFromNetwork && LocalAppContextSwitches.UseCompatibilityProcessSni && !_parser.MARSOn && SupportsDirectIo;
            int directBytesRead = 0;
            uint error;

            bool shouldDecrement = false;
            try
            {
                Interlocked.Increment(ref _readingCount);
                shouldDecrement = true;

                if (readFromNetwork)
                {
                    if (useDirectRead)
                    {
                        NormalizeInBufferToPacketSize();
                    }
                    error = TdsEnums.SNI_UNINITIALIZED;
                    readPacket = useDirectRead
                        ? ReadSyncOverAsyncDirectWithError(_inBuff.AsSpan(), GetTimeoutRemaining(), out directBytesRead, out error)
                        : ReadSyncOverAsync(GetTimeoutRemaining(), out error);
                }
                else
                {
                    error = TdsEnums.SNI_SUCCESS;
                }

                Interlocked.Decrement(ref _readingCount);
                shouldDecrement = false;

                if (_parser.MARSOn)
                { // Only take reset lock on MARS and Async.
                    CheckSetResetConnectionState(error, CallbackType.Read);
                }

                if (TdsEnums.SNI_SUCCESS == error)
                {
                    // Success - process results!

                    if (readFromNetwork && !useDirectRead)
                    {
                        Debug.Assert(!IsPacketEmpty(readPacket), "ReadNetworkPacket cannot be null in synchronous operation!");
                    }

                    if (useDirectRead)
                    {
                        ProcessDirectSniPacket(_inBuff, directBytesRead, TdsEnums.SNI_SUCCESS);
                    }
                    else
                    {
                        ProcessSniPacket(readPacket, TdsEnums.SNI_SUCCESS);
                    }
#if DEBUG
                    if (s_forcePendingReadsToWaitForUser)
                    {
                        _networkPacketTaskSource = new TaskCompletionSource<object>();
                        Interlocked.MemoryBarrier();
                        _networkPacketTaskSource.Task.Wait();
                        _networkPacketTaskSource = null;
                    }
#endif
                }
                else
                {
                    // Failure!
                    if (readFromNetwork && !useDirectRead)
                    {
                        Debug.Assert(!IsValidPacket(readPacket), "unexpected readPacket without corresponding SNIPacketRelease");
                    }

                    ReadSniError(this, error);
                }
            }
            finally
            {
                if (shouldDecrement)
                {
                    Interlocked.Decrement(ref _readingCount);
                }

                if (readFromNetwork && !useDirectRead)
                {
                    if (!IsPacketEmpty(readPacket))
                    {
                        ReleasePacket(readPacket);
                    }
                }

                AssertValidState();
            }
        }

        private PacketHandle ReadSyncOverAsyncDirectWithError(Span<byte> destination, int timeoutRemaining, out int bytesRead, out uint error)
        {
            error = ReadSyncOverAsyncDirect(destination, timeoutRemaining, out bytesRead);
            return EmptyReadPacket;
        }

        public void ReadAsyncCallback(PacketHandle packet, uint error) =>
            ReadAsyncCallbackInternal(packet, error, isSyncCompletion: false);

        public void ReadAsyncCallback(IntPtr key, PacketHandle packet, uint error) =>
            ReadAsyncCallbackInternal(packet, error, isSyncCompletion: false);

        internal void ReadDirectAsyncCallback(byte[] buffer, int bytesRead, uint error) =>
            ReadAsyncCallbackInternal(EmptyReadPacket, error, isSyncCompletion: false, isDirectRead: true, directBuffer: buffer, directBytesRead: bytesRead);

        internal void ReadAsyncSliceCallback(byte[] sliceBuffer, int sliceOffset, int sliceLength) =>
            ReadAsyncCallbackInternal(EmptyReadPacket, 0, isSyncCompletion: false, isDirectRead: false, directBuffer: sliceBuffer, directBytesRead: sliceLength, invokeReadCompletion: true, directOffset: sliceOffset, isDirectSlice: true);

        private void ReadAsyncCallbackInternal(PacketHandle packet, uint error, bool isSyncCompletion, bool isDirectRead = false, byte[] directBuffer = null, int directBytesRead = 0, bool invokeReadCompletion = true, int directOffset = 0, bool isDirectSlice = false)
        {
            // Key never used.
            // Note - it's possible that when native calls managed that an asynchronous exception
            // could occur in the native->managed transition, which would
            // have two impacts:
            // 1) user event not called
            // 2) DecrementPendingCallbacks not called, which would mean this object would be leaked due
            //    to the outstanding GCRoot until AppDomain.Unload.
            // We live with the above for the time being due to the constraints of the current
            // reliability infrastructure provided by the CLR.
            SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.ReadAsyncCallback | Info | State Object Id {0}, Entered ReadAsyncCallback.", _objectID);

            TaskCompletionSource<object> source = _networkPacketTaskSource;
            ISniReadCompletion completion = invokeReadCompletion ? Interlocked.Exchange(ref _readCompletion, null) : null;
#if DEBUG
            if ((s_forcePendingReadsToWaitForUser) && (_realNetworkPacketTaskSource != null))
            {
                source = _realNetworkPacketTaskSource;
            }
#endif

            // The mars physical connection can get a callback
            // with a packet but no result after the connection is closed.
            if (source == null && completion == null && _parser._pMarsPhysicalConObj == this)
            {
                return;
            }

            bool processFinallyBlock = true;
            try
            {
#if NET
                // Closing a MARS connection can complete and clear a session's task before
                // its pending error callback arrives. It must still retire the callback count.
                bool hasWaiter = source != null || completion != null || !invokeReadCompletion;
                Debug.Assert(
                    ((isDirectRead || isDirectSlice) && hasWaiter) ||
                    (packet.Type == 0 && PartialPacketContainsCompletePacket()) ||
                    (!invokeReadCompletion) ||
                    (completion != null) ||
                    (CheckPacket(packet, source) && source != null) ||
                    (source == null && completion == null && error != 0 && _parser.MARSOn &&
                        (_parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken)),
                    "AsyncResult null on callback");
#else
                Debug.Assert(CheckPacket(packet, source), "AsyncResult null on callback");
#endif

                if (_parser.MARSOn)
                {
                    // Only take reset lock on MARS and Async.
                    CheckSetResetConnectionState(error, CallbackType.Read);
                }

                // The timer thread may be unreliable under high contention scenarios. It cannot be
                // assumed that the timeout has happened on the timer thread callback. Check the timeout
                // synchronously and then call OnTimeoutSync to force an atomic change of state.
                if (TimeoutHasExpired)
                {
                    OnTimeoutSync(asyncClose: true);
                }

                // try to change to the stopped state but only do so if currently in the running state
                // and use cmpexch so that all changes out of the running state are atomic
                int previousState = Interlocked.CompareExchange(ref _timeoutState, TimeoutState.Stopped, TimeoutState.Running);

                // Leave the sticky timer armed on normal completion to avoid 2 global TimerQueue locks per query.
                if (Volatile.Read(ref _timeoutState) != TimeoutState.Running)
                {
                    _timeoutIdentityValue = 0;
                }

                if (isDirectSlice)
                {
                    ProcessSniSlice(directBuffer, directOffset, directBytesRead);
                }
                else if (isDirectRead)
                {
                    ProcessDirectSniPacket(directBuffer, directBytesRead, error);
                }
                else
                {
                    ProcessSniPacket(packet, error);
                }
            }
            catch (Exception e)
            {
                processFinallyBlock = ADP.IsCatchableExceptionType(e);
                throw;
            }
            finally
            {
                // pendingCallbacks may be 2 after decrementing, this indicates that a fatal timeout is occurring, and therefore we shouldn't complete the task
                int pendingCallbacks = DecrementPendingCallbacks(false); // may dispose of GC handle.
                if (processFinallyBlock && pendingCallbacks < 2)
                {
                    if (source != null)
                    {
                        if (error == 0)
                        {
                            if (_executionContext != null)
                            {
                                ExecutionContext.Run(_executionContext, s_readAsyncCallbackComplete, source);
                            }
                            else
                            {
                                source.TrySetResult(null);
                            }
                        }
                        else
                        {
                            if (_executionContext != null)
                            {
                                ExecutionContext.Run(_executionContext, state => ReadAsyncCallbackCaptureException((TaskCompletionSource<object>)state), source);
                            }
                            else
                            {
                                ReadAsyncCallbackCaptureException(source);
                            }
                        }
                    }
                    else if (completion != null)
                    {
                        if (error == 0)
                        {
                            if (_executionContext != null)
                            {
                                ExecutionContext.Run(_executionContext, ReadAsyncCallbackCompleteForCompletion, completion);
                            }
                            else
                            {
                                completion.OnReadCompleted();
                            }
                        }
                        else
                        {
                            if (_executionContext != null)
                            {
                                ExecutionContext.Run(_executionContext, state => ReadAsyncCallbackCaptureExceptionForCompletion((ISniReadCompletion)state), completion);
                            }
                            else
                            {
                                ReadAsyncCallbackCaptureExceptionForCompletion(completion);
                            }
                        }
                    }
                }

                AssertValidState();
            }
        }

        internal void OnConnectionClosed()
        {
            // the stateObj is not null, so the async invocation that registered this callback
            // via the SqlReferenceCollection has not yet completed.  We will look for a
            // _networkPacketTaskSource and mark it faulted.  If we don't find it, then
            // TdsParserStateObject.ReadSni will abort when it does look to see if the parser
            // is open.  If we do, then when the call that created it completes and a continuation
            // is registered, we will ensure the completion is called.

            // Note, this effort is necessary because when the app domain is being unloaded,
            // we don't get callback from SNI.

            // first mark parser broken.  This is to ensure that ReadSni will abort if it has
            // not yet executed.
            Parser.State = TdsParserState.Broken;
            Parser.Connection.BreakConnection();

            // Ensure that changing state occurs before checking _networkPacketTaskSource
            Interlocked.MemoryBarrier();

            // then check for networkPacketTaskSource
            TaskCompletionSource<object> taskSource = _networkPacketTaskSource;
            if (taskSource != null)
            {
                taskSource.TrySetException(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            ISniReadCompletion readCompletion = Interlocked.Exchange(ref _readCompletion, null);
            if (readCompletion != null)
            {
                readCompletion.OnReadFaulted(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            taskSource = _writeCompletionSource;
            if (taskSource != null)
            {
                taskSource.TrySetException(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }
            if (_writeCompletion.IsArmed)
            {
                _writeCompletion.TryCompleteException(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }
        }

        internal void TryFailPendingWriteCompletions(Exception exception)
        {
            TaskCompletionSource<object> writeCompletionSource = _writeCompletionSource;
            if (writeCompletionSource != null)
            {
                writeCompletionSource.TrySetException(ADP.ExceptionWithStackTrace(exception));
            }
            if (_writeCompletion.IsArmed)
            {
                _writeCompletion.TryCompleteException(ADP.ExceptionWithStackTrace(exception));
            }
        }

        public void SetTimeoutStateStopped()
        {
            Interlocked.Exchange(ref _timeoutState, TimeoutState.Stopped);
            _timeoutIdentityValue = 0;
        }

        public bool IsTimeoutStateExpired
        {
            get
            {
                int state = _timeoutState;
                return state == TimeoutState.ExpiredAsync || state == TimeoutState.ExpiredSync;
            }
        }

        private void OnTimeoutAsync(object state)
        {
            if (_enforceTimeoutDelay)
            {
                Thread.Sleep(_enforcedTimeoutDelayInMilliSeconds);
            }

            lock (_timeoutSync)
            {
                if (_timeoutDisposed)
                {
                    return;
                }

                if (Volatile.Read(ref _timeoutState) != TimeoutState.Running)
                {
                    // Sticky timer fired after the previous query already completed; mark disarmed and exit.
                    _timerArmed = false;
                    _armedDueTicks = 0;
                    return;
                }

                if (!_enforceTimeoutDelay)
                {
                    long timeoutTime = Volatile.Read(ref _timeoutTime);
                    if (!TdsParserStaticMethods.TimeoutHasExpired(timeoutTime))
                    {
                        if (timeoutTime == 0)
                        {
                            // Deadline not materialized yet (e.g., SendAttention reset timeout); do not mutate _timeoutMilliseconds.
                            long pendingMs = Volatile.Read(ref _timeoutMilliseconds);
                            if (pendingMs > 0)
                            {
                                int rearmMs = (int)Math.Min((long)int.MaxValue, pendingMs);
                                _timerArmed = true;
                                _armedDueTicks = 0;
                                ChangeNetworkPacketTimeout(rearmMs, Timeout.Infinite);
                            }
                            else
                            {
                                _timerArmed = false;
                                _armedDueTicks = 0;
                            }
                            return;
                        }

                        int remaining = TdsParserStaticMethods.GetTimeoutMilliseconds(timeoutTime);
                        if (remaining < 0)
                        {
                            // Current running operation has an infinite timeout (CommandTimeout=0): disarm and never time it out.
                            _timerArmed = false;
                            _armedDueTicks = 0;
                            return;
                        }
                        if (remaining > 0)
                        {
                            _timerArmed = true;
                            _armedDueTicks = timeoutTime;
                            ChangeNetworkPacketTimeout(remaining, Timeout.Infinite);
                            return;
                        }
                    }
                }

                // Deadline reached: one-shot timer has fired, mark disarmed before handling timeout outside lock.
                _timerArmed = false;
                _armedDueTicks = 0;
            }

            OnTimeoutCore(TimeoutState.Running, TimeoutState.ExpiredAsync);
        }

        private bool OnTimeoutSync(bool asyncClose = false)
        {
            return OnTimeoutCore(TimeoutState.Running, TimeoutState.ExpiredSync, asyncClose);
        }

        /// <summary>
        /// attempts to change the timeout state from the expected state to the target state and if it succeeds
        /// will setup the the stateobject into the timeout expired state
        /// </summary>
        /// <param name="expectedState">the state that is the expected current state, state will change only if this is correct</param>
        /// <param name="targetState">the state that will be changed to if the expected state is correct</param>
        /// <param name="asyncClose">any close action to be taken by an async task to avoid deadlock.</param>
        /// <returns>boolean value indicating whether the call changed the timeout state</returns>
        private bool OnTimeoutCore(int expectedState, int targetState, bool asyncClose = false)
        {
            Debug.Assert(targetState == TimeoutState.ExpiredAsync || targetState == TimeoutState.ExpiredSync, "OnTimeoutCore must have an expiry state as the targetState");

            bool retval = false;
            if (Interlocked.CompareExchange(ref _timeoutState, targetState, expectedState) == expectedState)
            {
                retval = true;
                // lock protects against Close and Cancel
                lock (SyncLock)
                {
                    if (!_attentionSent)
                    {
                        AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, 0x00, TdsEnums.MIN_ERROR_CLASS, _parser.Server, _parser.Connection.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));

                        // Grab a reference to the _networkPacketTaskSource in case it becomes null while we are trying to use it
                        TaskCompletionSource<object> source = _networkPacketTaskSource;
                        long readGeneration;
                        ISniReadCompletion readCompletion;
                        while (true)
                        {
                            readGeneration = Volatile.Read(ref _readCompletionGeneration);
                            readCompletion = Volatile.Read(ref _readCompletion);
                            if (readCompletion == null || Volatile.Read(ref _readCompletionGeneration) == readGeneration)
                            {
                                break;
                            }
                        }

                        if (_parser.Connection.IsInPool)
                        {
                            // We should never timeout if the connection is currently in the pool: the safest thing to do here is to doom the connection to avoid corruption
                            Debug.Assert(_parser.Connection.IsConnectionDoomed, "Timeout occurred while the connection is in the pool");
                            _parser.State = TdsParserState.Broken;
                            _parser.Connection.BreakConnection();
                            if (source != null)
                            {
                                source.TrySetCanceled();
                            }
                            else
                            {
                                ISniReadCompletion rc = Interlocked.Exchange(ref _readCompletion, null);
                                rc?.OnReadFaulted(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
                            }
                        }
                        else if (_parser.State == TdsParserState.OpenLoggedIn)
                        {
                            try
                            {
                                SendAttention(mustTakeWriteLock: true, asyncClose);
                            }
                            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
                            {
                                // if unable to send attention, cancel the _networkPacketTaskSource to
                                // request the parser be broken.  SNIWritePacket errors will already
                                // be in the _errors collection.
                                if (source != null)
                                {
                                    source.TrySetCanceled();
                                }
                                else
                                {
                                    ISniReadCompletion rc = Interlocked.Exchange(ref _readCompletion, null);
                                    rc?.OnReadFaulted(e);
                                }
                            }
                        }

                        // If we still haven't received a packet then we don't want to actually close the connection
                        // from another thread, so complete the pending operation as cancelled, informing them to break it
                        if (source != null || readCompletion != null)
                        {
                            Task.Delay(AttentionTimeoutSeconds * 1000).ContinueWith(_ =>
                            {
                                // Only break the connection if the read didn't finish (generation guards against pooled ISniReadCompletion ABA)
                                bool stillPending = source != null
                                    ? !source.Task.IsCompleted
                                    : (Volatile.Read(ref _readCompletion) == readCompletion && Volatile.Read(ref _readCompletionGeneration) == readGeneration);
                                if (stillPending)
                                {
                                    int pendingCallback = IncrementPendingCallbacks();
                                    try
                                    {
                                        bool stillPendingNow = source != null
                                            ? !source.Task.IsCompleted
                                            : (Volatile.Read(ref _readCompletion) == readCompletion && Volatile.Read(ref _readCompletionGeneration) == readGeneration);
                                        // If pendingCallback is at 3, then ReadAsyncCallback hasn't been called yet
                                        // So it is safe for us to break the connection and cancel the Task (since we are not sure that ReadAsyncCallback will ever be called)
                                        if ((pendingCallback == 3) && stillPendingNow)
                                        {
                                            Debug.Assert(source == null || source == _networkPacketTaskSource, "_networkPacketTaskSource which is being timed is not the current task source");

                                            if (source == null)
                                            {
                                                if (Interlocked.CompareExchange(ref _readCompletionGeneration, readGeneration + 1, readGeneration) != readGeneration
                                                    || Interlocked.CompareExchange(ref _readCompletion, null, readCompletion) != readCompletion)
                                                {
                                                    return;
                                                }
                                            }

                                            // Try to throw the timeout exception and store it in the task
                                            bool exceptionStored = false;
                                            Exception timeoutEx = null;
                                            try
                                            {
                                                CheckThrowSNIException();
                                            }
                                            catch (Exception ex)
                                            {
                                                timeoutEx = ex;
                                                if (source != null && source.TrySetException(ex))
                                                {
                                                    exceptionStored = true;
                                                }
                                            }

                                            // Ensure that the connection is no longer usable
                                            // This is needed since the timeout error added above is non-fatal (and so throwing it won't break the connection)
                                            _parser.State = TdsParserState.Broken;
                                            _parser.Connection.BreakConnection();

                                            if (source != null)
                                            {
                                                // If we didn't get an exception (something else observed it?) then ensure that the task is cancelled
                                                if (!exceptionStored)
                                                {
                                                    source.TrySetCanceled();
                                                }
                                            }
                                            else
                                            {
                                                readCompletion.OnReadFaulted(timeoutEx ?? new OperationCanceledException());
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        DecrementPendingCallbacks(release: false);
                                    }
                                }
                            });
                        }
                    }
                }
            }
            return retval;
        }

        private uint GetSniPacket(PacketHandle packet, ref uint dataSize)
        {
            return SniPacketGetData(packet, _inBuff, ref dataSize);
        }

        /// <summary>
        /// Initiates an async packet read using a zero-allocation <see cref="ISniReadCompletion"/>.
        /// Returns <see langword="true"/> if the read completed synchronously (data is ready or error was recorded);
        /// returns <see langword="false"/> if I/O is pending and <paramref name="completion"/> will be notified.
        /// </summary>
        internal bool TryReadSni(ISniReadCompletion completion)
        {
            Debug.Assert(completion != null, "completion must not be null");
            _networkPacketTaskSource = null;
            Interlocked.Increment(ref _readCompletionGeneration);
            Volatile.Write(ref _readCompletion, completion);
            Interlocked.MemoryBarrier();

            if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
            {
                Volatile.Write(ref _readCompletion, null);
                throw ADP.ClosedConnectionError();
            }

            PacketHandle readPacket = default;
            uint error = 0;
            bool readFromNetwork = true;
            bool useDirectRead = false;
            int directBytesRead = 0;

            try
            {
                // Materialize _timeoutTime before flipping _timeoutState to Running so OnTimeoutAsync
                // always observes the concrete deadline and never races with _timeoutMilliseconds.
                int msecsRemaining = GetTimeoutRemaining();

                int previousTimeoutState = Interlocked.CompareExchange(ref _timeoutState, TimeoutState.Running, TimeoutState.Stopped);
                int myTimeoutIdentity;
                if (previousTimeoutState == TimeoutState.Stopped)
                {
                    Debug.Assert(_timeoutIdentityValue == 0, "timer was previously stopped without resetting the _identityValue");
                    myTimeoutIdentity = Interlocked.Increment(ref _timeoutIdentitySource);
                    _timeoutIdentityValue = myTimeoutIdentity;
                }
                else
                {
                    myTimeoutIdentity = _timeoutIdentityValue;
                }

                SessionHandle handle = default;

                Interlocked.Increment(ref _readingCount);
                try
                {
                    handle = SessionHandle;
                    readFromNetwork = !PartialPacketContainsCompletePacket();
                    if (readFromNetwork)
                    {
                        if (!handle.IsNull)
                        {
                            IncrementPendingCallbacks();
                            useDirectRead = LocalAppContextSwitches.UseCompatibilityProcessSni && !_parser.MARSOn && SupportsDirectIo;
                            if (useDirectRead)
                            {
                                NormalizeInBufferToPacketSize();
                                error = ReadAsyncDirect(handle, _inBuff, out directBytesRead);
                            }
                            else
                            {
                                readPacket = ReadAsync(handle, out error);
                            }

                            if (!(TdsEnums.SNI_SUCCESS == error || TdsEnums.SNI_SUCCESS_IO_PENDING == error))
                            {
                                DecrementPendingCallbacks(false);
                            }
                        }
                    }
                    else
                    {
                        IncrementPendingCallbacks();
                        readPacket = default;
                        error = TdsEnums.SNI_SUCCESS;
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _readingCount);
                }

                if (handle.IsNull)
                {
                    Volatile.Write(ref _readCompletion, null);
                    throw ADP.ClosedConnectionError();
                }

                if (TdsEnums.SNI_SUCCESS == error)
                {
                    Volatile.Write(ref _readCompletion, null);
                    if (useDirectRead)
                    {
                        ReadAsyncCallbackInternal(EmptyReadPacket, 0, isSyncCompletion: true, isDirectRead: true, directBuffer: _inBuff, directBytesRead: directBytesRead, invokeReadCompletion: false);
                    }
                    else
                    {
                        ReadAsyncCallbackInternal(readPacket, 0, isSyncCompletion: true, invokeReadCompletion: false);
                        if (LocalAppContextSwitches.UseManagedNetworking && readFromNetwork && !IsPacketEmpty(readPacket))
                        {
                            ReleasePacket(readPacket);
                        }
                    }
                    return true;
                }
                else if (TdsEnums.SNI_SUCCESS_IO_PENDING != error)
                {
                    Volatile.Write(ref _readCompletion, null);
                    ReadSniError(this, error);
                    SetTimeoutStateStopped();
                    DisarmNetworkPacketTimeout(resetIdentity: true);
                    return true;
                }
                else if (msecsRemaining == 0)
                {
                    DisarmNetworkPacketTimeout(resetIdentity: false);
                    OnTimeoutSync();
                    return false;
                }
                else if (msecsRemaining > 0)
                {
                    ArmNetworkPacketTimeoutIfPending(myTimeoutIdentity, msecsRemaining);
                }

                return false;
            }
            catch
            {
                Volatile.Write(ref _readCompletion, null);
                throw;
            }
            finally
            {
                if (!LocalAppContextSwitches.UseManagedNetworking)
                {
                    if (readFromNetwork && !IsPacketEmpty(readPacket))
                    {
                        ReleasePacket(readPacket);
                    }
                }
                AssertValidState();
            }
        }

        /// <summary>
        /// Awaits the next TDS packet read using a reusable <see cref="TdsAsyncReadCompletion"/>.
        /// Completes synchronously without allocation when data is already available or read synchronously.
        /// </summary>
        internal ValueTask<bool> ReadSniValueTaskAsync()
        {
            ValueTask<bool> vt = _readAwaiter.Arm(runContinuationsAsynchronously: _parser.MARSOn);
            try
            {
                bool syncDone = TryReadSni(_readAwaiter);
                if (syncDone)
                {
                    if (_readAwaiter.TryDisarmOrGetFault(out Exception fault))
                    {
                        return new ValueTask<bool>(true);
                    }
                    return ValueTask.FromException<bool>(fault);
                }
                return vt;
            }
            catch
            {
                _readAwaiter.DisarmIfNotCompleted();
                throw;
            }
        }

        internal void ReadSni(TaskCompletionSource<object> completion)
        {
            Debug.Assert(_networkPacketTaskSource == null || ((_asyncReadWithoutSnapshot) && (_networkPacketTaskSource.Task.IsCompleted)), "Pending async call or failed to replay snapshot when calling ReadSni");
            _networkPacketTaskSource = completion;

            // Ensure that setting the completion source is completed before checking the state
            Interlocked.MemoryBarrier();

            // We must check after assigning _networkPacketTaskSource to avoid races with
            // SqlCommand.OnConnectionClosed
            if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
            {
                throw ADP.ClosedConnectionError();
            }

#if DEBUG
            if (s_forcePendingReadsToWaitForUser)
            {
                _realNetworkPacketTaskSource = new TaskCompletionSource<object>();
            }
#endif

            PacketHandle readPacket = default;

            uint error = 0;
            bool readFromNetwork = true;
            bool useDirectRead = false;
            int directBytesRead = 0;

            try
            {
                Debug.Assert(completion != null, "Async on but null asyncResult passed");

                // -1 == Infinite
                //  0 == Already timed out (NOTE: To simulate the same behavior as sync we will only timeout on 0 if we receive an IO Pending from SNI)
                // >0 == Actual timeout remaining
                // Materialize _timeoutTime before flipping _timeoutState to Running so OnTimeoutAsync
                // always observes the concrete deadline and never races with _timeoutMilliseconds.
                int msecsRemaining = GetTimeoutRemaining();

                // if the state is currently stopped then change it to running and allocate a new identity value from
                // the identity source. The identity value is used to correlate timer callback events to the currently
                // running timeout and prevents a late timer callback affecting a result it does not relate to
                int previousTimeoutState = Interlocked.CompareExchange(ref _timeoutState, TimeoutState.Running, TimeoutState.Stopped);

                int myTimeoutIdentity;
                if (previousTimeoutState == TimeoutState.Stopped)
                {
                    Debug.Assert(_timeoutIdentityValue == 0, "timer was previously stopped without resetting the _identityValue");
                    myTimeoutIdentity = Interlocked.Increment(ref _timeoutIdentitySource);
                    _timeoutIdentityValue = myTimeoutIdentity;
                }
                else
                {
                    myTimeoutIdentity = _timeoutIdentityValue;
                }

                SessionHandle handle = default;

                Interlocked.Increment(ref _readingCount);
                try
                {
                    handle = SessionHandle;

                    readFromNetwork = !PartialPacketContainsCompletePacket();
                    if (readFromNetwork)
                    {
                        if (!handle.IsNull)
                        {
                            IncrementPendingCallbacks();

                            useDirectRead = LocalAppContextSwitches.UseCompatibilityProcessSni && !_parser.MARSOn && SupportsDirectIo;
                            if (useDirectRead)
                            {
                                NormalizeInBufferToPacketSize();
                                error = ReadAsyncDirect(handle, _inBuff, out directBytesRead);
                            }
                            else
                            {
                                readPacket = ReadAsync(handle, out error);
                            }

                            if (!(TdsEnums.SNI_SUCCESS == error || TdsEnums.SNI_SUCCESS_IO_PENDING == error))
                            {
                                DecrementPendingCallbacks(false); // Failure - we won't receive callback!
                            }
                        }
                    }
                    else
                    {
                        // this call to IncrementPendingCallbacks is required for balance
                        // the _pendingCallbacks counter will be unconditionally decremented in ReadAsyncCallback
                        //  so we must make sure that even though we are not making a network call that we do
                        //  not cause an incorrect decrement which will cause disconnection from the native
                        //  component
                        IncrementPendingCallbacks();
                        readPacket = default;
                        error = TdsEnums.SNI_SUCCESS;
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _readingCount);
                }

                if (handle.IsNull)
                {
                    throw ADP.ClosedConnectionError();
                }

                if (TdsEnums.SNI_SUCCESS == error)
                { // Success - process results!
                    Debug.Assert(!readFromNetwork || useDirectRead || IsValidPacket(readPacket), "ReadNetworkPacket should not have been null on this async operation!");
                    if (useDirectRead)
                    {
                        ReadAsyncCallbackInternal(EmptyReadPacket, 0, isSyncCompletion: true, isDirectRead: true, directBuffer: _inBuff, directBytesRead: directBytesRead);
                    }
                    else
                    {
                        ReadAsyncCallbackInternal(readPacket, 0, isSyncCompletion: true);

                        // Only release packet for Managed SNI as for Native SNI packet is released in finally block.
                        if (LocalAppContextSwitches.UseManagedNetworking && readFromNetwork && !IsPacketEmpty(readPacket))
                        {
                            ReleasePacket(readPacket);
                        }
                    }
                }
                else if (TdsEnums.SNI_SUCCESS_IO_PENDING != error)
                { // FAILURE!
                    Debug.Assert(IsPacketEmpty(readPacket), "unexpected readPacket without corresponding SNIPacketRelease");

                    ReadSniError(this, error);
#if DEBUG
                    if ((s_forcePendingReadsToWaitForUser) && (_realNetworkPacketTaskSource != null))
                    {
                        _realNetworkPacketTaskSource.TrySetResult(null);
                    }
                    else
#endif
                    {
                        _networkPacketTaskSource.TrySetResult(null);
                    }
                    // Disable timeout timer on error
                    SetTimeoutStateStopped();
                    DisarmNetworkPacketTimeout(resetIdentity: true);
                }
                else if (msecsRemaining == 0)
                {
                    // Got IO Pending, but we have no time left to wait
                    // disable the timer and set the error state by calling OnTimeoutSync
                    DisarmNetworkPacketTimeout(resetIdentity: false);
                    OnTimeoutSync();
                }
                else if (msecsRemaining > 0)
                {
                    ArmNetworkPacketTimeoutIfPending(myTimeoutIdentity, msecsRemaining);
                }
                // DO NOT HANDLE PENDING READ HERE - which is TdsEnums.SNI_SUCCESS_IO_PENDING state.
                // That is handled by user who initiated async read, or by ReadNetworkPacket which is sync over async.
            }
            finally
            {
                if (!LocalAppContextSwitches.UseManagedNetworking)
                {
                    if (readFromNetwork && !IsPacketEmpty(readPacket))
                    {
                        // Be sure to release packet, otherwise it will be leaked by native.
                        ReleasePacket(readPacket);
                    }
                }
                AssertValidState();
            }
        }

        // This method should only be called by ReadSni!  If not - it may have problems with timeouts!
        private void ReadSniError(TdsParserStateObject stateObj, uint error)
        {
            if (TdsEnums.SNI_WAIT_TIMEOUT == error)
            {
                Debug.Assert(_syncOverAsync, "Should never reach here with async on!");
                bool fail = false;

                if (IsTimeoutStateExpired)
                { // This is now our second timeout - time to give up.
                    fail = true;
                }
                else
                {
                    stateObj.SetTimeoutStateStopped();
                    Debug.Assert(_parser.Connection != null, "SqlConnectionInternalTds handler can not be null at this point.");
                    AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, 0x00, TdsEnums.MIN_ERROR_CLASS, _parser.Server, _parser.Connection.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));

                    if (!stateObj._attentionSent)
                    {
                        if (stateObj.Parser.State == TdsParserState.OpenLoggedIn)
                        {
                            stateObj.SendAttention(mustTakeWriteLock: true);

                            PacketHandle syncReadPacket = default;
                            bool readFromNetwork = true;
                            bool shouldDecrement = false;
                            try
                            {
                                Interlocked.Increment(ref _readingCount);
                                shouldDecrement = true;
                                readFromNetwork = !PartialPacketContainsCompletePacket();
                                if (readFromNetwork)
                                {
                                    syncReadPacket = ReadSyncOverAsync(stateObj.GetTimeoutRemaining(), out error);
                                }
                                else
                                {
                                    error = TdsEnums.SNI_SUCCESS;
                                }

                                Interlocked.Decrement(ref _readingCount);
                                shouldDecrement = false;

                                if (TdsEnums.SNI_SUCCESS == error)
                                {
                                    // We will end up letting the run method deal with the expected done:done_attn token stream.
                                    stateObj.ProcessSniPacket(syncReadPacket, TdsEnums.SNI_SUCCESS);
                                    return;
                                }
                                else
                                {
                                    Debug.Assert(!readFromNetwork || !IsValidPacket(syncReadPacket), "unexpected syncReadPacket without corresponding SNIPacketRelease");
                                    fail = true; // Subsequent read failed, time to give up.
                                }
                            }
                            finally
                            {
                                if (shouldDecrement)
                                {
                                    Interlocked.Decrement(ref _readingCount);
                                }

                                if (readFromNetwork && !IsPacketEmpty(syncReadPacket))
                                {
                                    // Be sure to release packet, otherwise it will be leaked by native.
                                    ReleasePacket(syncReadPacket);
                                }
                            }
                        }
                        else
                        {
                            if (_parser._loginWithFailover)
                            {
                                // For DbMirroring Failover during login, never break the connection, just close the TdsParser
                                _parser.Disconnect();
                            }
                            else if ((_parser.State == TdsParserState.OpenNotLoggedIn)
                                && (_parser.Connection.MultiSubnetFailover))
                            {
                                // For MultiSubnet Failover during login, never break the connection, just close the TdsParser
                                _parser.Disconnect();
                            }
                            else
                            {
                                fail = true; // We aren't yet logged in - just fail.
                            }
                        }
                    }
                }

                if (fail)
                {
                    _parser.State = TdsParserState.Broken; // We failed subsequent read, we have to quit!
                    _parser.Connection.BreakConnection();
                }
            }
            else
            {
                // Caution: ProcessSNIError  always  returns a fatal error!
                AddError(_parser.ProcessSNIError(stateObj));
            }
            ThrowExceptionAndWarning();

            AssertValidState();
        }

        /// <summary>
        /// Checks to see if the underlying connection is still alive (used by connection pool resiliency)
        /// NOTE: This is not safe to do on a connection that is currently in use
        /// NOTE: This will mark the connection as broken if it is found to be dead
        /// </summary>
        /// <param name="throwOnException">If true then an exception will be thrown if the connection is found to be dead, otherwise no exception will be thrown</param>
        /// <returns>True if the connection is still alive, otherwise false</returns>
        internal bool IsConnectionAlive(bool throwOnException)
        {
            Debug.Assert(_parser.Connection == null || _parser.Connection.Pool != null, "Shouldn't be calling IsConnectionAlive on non-pooled connections");
            bool isAlive = true;

            if (DateTime.UtcNow.Ticks - _lastSuccessfulIOTimer._value > CheckConnectionWindow)
            {
                if ((_parser == null) || ((_parser.State == TdsParserState.Broken) || (_parser.State == TdsParserState.Closed)))
                {
                    isAlive = false;
                    if (throwOnException)
                    {
                        throw SQL.ConnectionDoomed();
                    }
                }
                else if ((_pendingCallbacks > 1) || ((_parser.Connection != null) && (!_parser.Connection.IsInPool)))
                {
                    SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.IsConnectionAlive | Info | State Object Id {0}, This connection is currently in use, assume that the connection is 'alive'", _objectID);
                    // NOTE: SNICheckConnection is not currently supported for connections that are in use
                    Debug.Assert(true, "Call to IsConnectionAlive while connection is in use");
                }
                else
                {
                    SniContext = SniContext.Snix_Connect;

                    uint error = CheckConnection();
                    if ((error != TdsEnums.SNI_SUCCESS) && (error != TdsEnums.SNI_WAIT_TIMEOUT))
                    {
                        // Connection is dead
                        SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.IsConnectionAlive | Info | State Object Id {0}, received error {1} on idle connection", _objectID, (int)error);
                        isAlive = false;
                        if (throwOnException)
                        {
                            // Get the error from SNI so that we can throw the correct exception
                            AddError(_parser.ProcessSNIError(this));
                            ThrowExceptionAndWarning();
                        }
                    }
                    else
                    {
                        _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                    }
                }
            }

            return isAlive;
        }

        internal Task WriteByteSpan(ReadOnlySpan<byte> span, bool canAccumulate = true, TaskCompletionSource<object> completion = null)
        {
            return WriteBytes(span, span.Length, 0, canAccumulate, completion);
        }

        internal Task WriteByteArray(byte[] b, int len, int offsetBuffer, bool canAccumulate = true, TaskCompletionSource<object> completion = null)
        {
            return WriteBytes(ReadOnlySpan<byte>.Empty, len, offsetBuffer, canAccumulate, completion, b);
        }

        //
        // Takes a span or a byte array and writes it to the buffer
        // If you pass in a span and a null array then the span wil be used.
        // If you pass in a non-null array then the array will be used and the span is ignored.
        // if the span cannot be written into the current packet then the remaining contents of the span are copied to a
        // pooled array that will be used to callback into the method to continue the write operation and returned on completion.
        private Task WriteBytes(ReadOnlySpan<byte> b, int len, int offsetBuffer, bool canAccumulate = true, TaskCompletionSource<object> completion = null, byte[] array = null, bool isPooledArray = false)
        {
            if (array != null)
            {
                b = new ReadOnlySpan<byte>(array, offsetBuffer, len);
            }
            try
            {
                bool async = _parser._asyncWrite;  // NOTE: We are capturing this now for the assert after the Task is returned, since WritePacket will turn off async if there is an exception
                Debug.Assert(async || _asyncWriteCount == 0);
                // Do we have to send out in packet size chunks, or can we rely on netlib layer to break it up?
                // would prefer to do something like:
                //
                // if (len > what we have room for || len > out buf)
                //   flush buffer
                //   UnsafeNativeMethods.Write(b)
                //

                int offset = offsetBuffer;

                Debug.Assert(b.Length >= len, "Invalid length sent to WriteBytes()!");

                // loop through and write the entire array
                do
                {
                    if ((_outBytesUsed + len) > _outBuff.Length)
                    {
                        // If the remainder of the data won't fit into the buffer, then we have to put
                        // whatever we can into the buffer, and flush that so we can then put more into
                        // the buffer on the next loop of the while.

                        int remainder = _outBuff.Length - _outBytesUsed;

                        // write the remainder
                        Span<byte> copyTo = _outBuff.AsSpan(_outBytesUsed, remainder);
                        ReadOnlySpan<byte> copyFrom = b.Slice(0, remainder);

                        Debug.Assert(copyTo.Length == copyFrom.Length, $"copyTo.Length:{copyTo.Length} and copyFrom.Length{copyFrom.Length:D} should be the same");

                        copyFrom.CopyTo(copyTo);

                        offset += remainder;
                        _outBytesUsed += remainder;
                        len -= remainder;
                        b = b.Slice(remainder, len);

                        Task packetTask = WritePacket(TdsEnums.SOFTFLUSH, canAccumulate);

                        if (packetTask != null)
                        {
                            Task task = null;
                            Debug.Assert(async, "Returned task in sync mode");
                            if (completion == null)
                            {
                                completion = new TaskCompletionSource<object>();
                                task = completion.Task; // we only care about return from topmost call, so do not access Task property in other cases
                            }

                            if (array == null)
                            {
                                byte[] tempArray = ArrayPool<byte>.Shared.Rent(len);
                                Span<byte> copyTempTo = tempArray.AsSpan(0, len);

                                Debug.Assert(copyTempTo.Length == b.Length, $"copyTempTo.Length:{copyTempTo.Length} and copyTempFrom.Length:{b.Length:D} should be the same");

                                b.CopyTo(copyTempTo);
                                array = tempArray;
                                offset = 0;
                                isPooledArray = true;
                            }

                            WriteBytesSetupContinuation(array, len, completion, offset, packetTask, isPooledArray);
                            return task;
                        }
                    }
                    else
                    {
                        //((stateObj._outBytesUsed + len) <= stateObj._outBuff.Length )
                        // Else the remainder of the string will fit into the buffer, so copy it into the
                        // buffer and then break out of the loop.

                        Span<byte> copyTo = _outBuff.AsSpan(_outBytesUsed, len);
                        ReadOnlySpan<byte> copyFrom = b.Slice(0, len);

                        Debug.Assert(copyTo.Length == copyFrom.Length, $"copyTo.Length:{copyTo.Length} and copyFrom.Length:{copyFrom.Length:D} should be the same");

                        copyFrom.CopyTo(copyTo);

                        // handle out buffer bytes used counter
                        _outBytesUsed += len;
                        break;
                    }
                } while (len > 0);

                if (isPooledArray && array != null)
                {
                    ArrayPool<byte>.Shared.Return(array, clearArray: true);
                }

                if (completion != null)
                {
                    completion.SetResult(null);
                }
                return null;
            }
            catch (Exception e)
            {
                if (isPooledArray && array != null)
                {
                    ArrayPool<byte>.Shared.Return(array, clearArray: true);
                }

                if (completion != null)
                {
                    completion.SetException(e);
                    return null;
                }
                else
                {
                    throw;
                }
            }
        }

        // This is in its own method to avoid always allocating the lambda in WriteBytes
        private void WriteBytesSetupContinuation(byte[] array, int len, TaskCompletionSource<object> completion, int offset, Task packetTask, bool isPooledArray)
        {
            AsyncHelper.ContinueTask(
                packetTask,
                completion,
                onSuccess: () => WriteBytes(ReadOnlySpan<byte>.Empty, len: len, offsetBuffer: offset, canAccumulate: false, completion: completion, array: array, isPooledArray: isPooledArray),
                onFailure: isPooledArray ? _ => ArrayPool<byte>.Shared.Return(array, clearArray: true) : null,
                onCancellation: isPooledArray ? () => ArrayPool<byte>.Shared.Return(array, clearArray: true) : null);
        }

        /// <summary>
        /// Creates a human-readable message containing the <c>_inBytesRead</c>, <c>_inBytesUsed</c> counters
        /// and the used and unused portions of the <c>_inBuff</c> array to help diagnosing problems with
        /// packet parsing.
        /// </summary>
        /// <returns></returns>
        internal string DumpBuffer()
        {
            StringBuilder buffer = new StringBuilder(128);
            buffer.AppendLine("dumping buffer");
            buffer.AppendFormat("_inBytesRead = {0}", _inBytesRead).AppendLine();
            buffer.AppendFormat("_inBytesUsed = {0}", _inBytesUsed).AppendLine();
            int cc = 0; // character counter
            int i;
            buffer.AppendLine("used buffer:");
            for (i=0; i< _inBytesUsed; i++)
            {
                if (cc==16) {
                    buffer.AppendLine();
                    cc = 0;
                }
                buffer.AppendFormat("{0,-2:X2} ", _inBuff[i]);
                cc++;
            }
            if (cc>0)
            {
                buffer.AppendLine();
            }

            cc = 0;
            buffer.AppendLine("unused buffer:");
            for (i=_inBytesUsed; i<_inBytesRead; i++)
            {
                if (cc==16)
                {
                    buffer.AppendLine();
                    cc = 0;
                }
                buffer.AppendFormat("{0,-2:X2} ", _inBuff[i]);
                cc++;
            }
            if (cc>0)
            {
                buffer.AppendLine();
            }
            return buffer.ToString();
        }

        internal void SetSnapshot()
        {
            StateSnapshot snapshot = _snapshot;
            if (snapshot is null)
            {
                snapshot = Interlocked.Exchange(ref _cachedSnapshot, null) ?? new StateSnapshot();
            }
            else
            {
                snapshot.Clear();
            }
            _snapshot = snapshot;
            Debug.Assert(_snapshot._storage == null);
            _snapshot.CaptureAsStart(this);
            _snapshotStatus = SnapshotStatus.NotActive;
        }

        internal void ResetSnapshot()
        {
            if (_snapshot != null)
            {
                StateSnapshot snapshot = _snapshot;
                _snapshot = null;
                snapshot.Clear();
                Interlocked.CompareExchange(ref _cachedSnapshot, snapshot, null);
            }
            if (_scratchContinuationBox != null)
            {
                _scratchContinuationBox.Buffer = null;
                _scratchContinuationBox.Length = 0;
            }
            _snapshotStatus = SnapshotStatus.NotActive;
        }

        /// <summary>
        /// Returns true if the state object is in the state of continuing from a previously stored snapshot packet
        /// meaning that consumers should resume from the point where they last needed more data instead of beginning
        /// to process packets in the snapshot from the beginning again
        /// </summary>
        /// <returns></returns>
        internal bool IsSnapshotContinuing()
        {
            return _snapshot != null &&
                _snapshot.ContinueEnabled &&
                _snapshotStatus == TdsParserStateObject.SnapshotStatus.ContinueRunning;
        }

        internal (bool CanContinue, bool IsStarting, bool IsContinuing) GetSnapshotStatuses()
        {
            bool canContinue = _snapshot != null && _snapshot.ContinueEnabled && _snapshotStatus != SnapshotStatus.NotActive;
            bool isStarting = false;
            bool isContinuing = false;
            if (canContinue)
            {
                isStarting = _snapshotStatus == SnapshotStatus.ReplayStarting;
                isContinuing = _snapshotStatus == SnapshotStatus.ContinueRunning;
            }
            return (canContinue, isStarting, isContinuing);
        }

        internal int GetSnapshotStorageLength<T>()
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "should not access snapshot accessor functions without first checking that the snapshot is available");
            if (_snapshot?._storage is ScratchContinuationBox box)
            {
                return box.Length;
            }
            return (_snapshot?._storage as IList<T>)?.Count ?? 0;
        }

        private sealed class ScratchContinuationBox
        {
            internal byte[] Buffer;
            internal int Length;
        }

        private ScratchContinuationBox _scratchContinuationBox;

        internal object PeekSnapshotStorage() => _snapshot?._storage;

        internal void SaveScratchSnapshotStorage(byte[] buffer, int length = 0)
        {
            ScratchContinuationBox box = _scratchContinuationBox ??= new ScratchContinuationBox();
            box.Buffer = buffer;
            box.Length = length;
            SetSnapshotStorage(box);
        }

        internal bool TryTakeOwnedScratchSnapshotStorage(byte[] scratch, out byte[] stored)
        {
            if (_snapshot?._storage is ScratchContinuationBox box &&
                scratch is not null &&
                ReferenceEquals(box.Buffer, scratch))
            {
                _snapshot._storage = null;
                stored = box.Buffer;
                box.Buffer = null;
                box.Length = 0;
                return true;
            }

            stored = null;
            return false;
        }

        internal object TryTakeSnapshotStorage()
        {
            Debug.Assert(_snapshot != null, "should not access snapshot accessor functions without first checking that the snapshot is present");
            object buffer = null;
            if (_snapshot != null)
            {
                buffer = _snapshot._storage;
                _snapshot._storage = null;
            }
            return buffer;
        }

        internal void SetSnapshotStorage(object buffer)
        {
            Debug.Assert(_snapshot != null, "should not access snapshot accessor functions without first checking that the snapshot is available");
            if (_snapshot != null)
            {
                _snapshot._storage = buffer;
            }
        }

        /// <summary>
        /// stores the countOfBytesCopiedFromCurrentPacket of bytes copied from the current packet in the snapshot allowing the total
        /// countOfBytesCopiedFromCurrentPacket to be calculated
        /// </summary>
        /// <param name="countOfBytesCopiedFromCurrentPacket"></param>
        internal void AddSnapshotDataSize(int countOfBytesCopiedFromCurrentPacket)
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to store packet data size");
            _snapshot.SetPacketDataSize(countOfBytesCopiedFromCurrentPacket);
        }

        internal void SetSnapshotRunningDataSize(int cumulativeBytesRead)
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to store packet data size");
            _snapshot.SetPacketRunningDataSize(cumulativeBytesRead);
        }

        /// <summary>
        /// clears the stored count of bytes to be copied from the all packets in the snapshot
        /// </summary>
        internal void ClearSnapshotDataSize()
        {
            Debug.Assert(_snapshot != null, "_snapshot must exist to store packet data size");
            _snapshot?.ClearPacketDataSize();
        }

        internal int GetSnapshotTotalSize()
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to read total size");
            Debug.Assert(_snapshotStatus != SnapshotStatus.NotActive, "_snapshot must be active read total size");
            return _snapshot.GetPacketDataOffset();
        }

        internal int GetSnapshotDataSize()
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to read packet data size");
            Debug.Assert(_snapshotStatus != SnapshotStatus.NotActive, "_snapshot must be active read packet data size");
            return _snapshot.GetPacketDataSize();
        }

        internal int GetSnapshotPacketID()
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to read packet data size");
            return _snapshot.GetPacketID();
        }

        /// <summary>
        /// sets a value on the snapshot to allow the ContinueEnabled property to return true. <br />
        /// this function should be called only by functions that explicitly support the snapshot status
        /// <see cref="SnapshotStatus.ContinueRunning"/> status
        /// </summary>
        internal void RequestContinue(bool value)
        {
            if (_snapshot != null)
            {
                _snapshot.RequestContinue(value);
            }
        }

        /// <summary>
        /// Debug Only: Ensures that the TdsParserStateObject has no lingering state and can safely be re-used
        /// </summary>
        [Conditional("DEBUG")]
        internal void AssertStateIsClean()
        {
            // If our TdsParser is closed or broken, then we don't really care about our state
            TdsParser parser = _parser;
            if ((parser != null) && (parser.State != TdsParserState.Closed) && (parser.State != TdsParserState.Broken))
            {
                // Async reads
                Debug.Assert(_snapshot == null && _snapshotStatus == SnapshotStatus.NotActive, "StateObj has leftover snapshot state");
                Debug.Assert(!_asyncReadWithoutSnapshot, "StateObj has AsyncReadWithoutSnapshot still enabled");
                Debug.Assert(_executionContext == null, "StateObj has a stored execution context from an async read");
                // Async writes
                Debug.Assert(_asyncWriteCount == 0, "StateObj still has outstanding async writes");
                Debug.Assert(_delayedWriteAsyncCallbackException == null, "StateObj has an unobserved exceptions from an async write");
                // Attention\Cancellation\Timeouts
                Debug.Assert(!HasReceivedAttention && !_attentionSent && !_attentionSending, $"StateObj is still dealing with attention: Sent: {_attentionSent}, Received: {HasReceivedAttention}, Sending: {_attentionSending}");
                Debug.Assert(!_cancelled, "StateObj still has cancellation set");
                Debug.Assert(_timeoutState == TimeoutState.Stopped, "StateObj still has internal timeout set");
                // Errors and Warnings
                Debug.Assert(!_hasErrorOrWarning, "StateObj still has stored errors or warnings");
            }
        }

#if DEBUG
        internal void CompletePendingReadWithSuccess(bool resetForcePendingReadsToWait)
        {
            TaskCompletionSource<object> realNetworkPacketTaskSource = _realNetworkPacketTaskSource;
            TaskCompletionSource<object> networkPacketTaskSource = _networkPacketTaskSource;

            Debug.Assert(s_forcePendingReadsToWaitForUser, "Not forcing pends to wait for user - can't force complete");
            Debug.Assert(networkPacketTaskSource != null, "No pending read to complete");

            try
            {
                if (realNetworkPacketTaskSource != null)
                {
                    // Wait for the real read to complete
                    realNetworkPacketTaskSource.Task.Wait();
                }
            }
            finally
            {
                if (networkPacketTaskSource != null)
                {
                    if (resetForcePendingReadsToWait)
                    {
                        s_forcePendingReadsToWaitForUser = false;
                    }

                    networkPacketTaskSource.TrySetResult(null);
                }
            }
        }

        internal void CompletePendingReadWithFailure(int errorCode, bool resetForcePendingReadsToWait)
        {
            TaskCompletionSource<object> realNetworkPacketTaskSource = _realNetworkPacketTaskSource;
            TaskCompletionSource<object> networkPacketTaskSource = _networkPacketTaskSource;

            Debug.Assert(s_forcePendingReadsToWaitForUser, "Not forcing pends to wait for user - can't force complete");
            Debug.Assert(networkPacketTaskSource != null, "No pending read to complete");

            try
            {
                if (realNetworkPacketTaskSource != null)
                {
                    // Wait for the real read to complete
                    realNetworkPacketTaskSource.Task.Wait();
                }
            }
            finally
            {
                if (networkPacketTaskSource != null)
                {
                    if (resetForcePendingReadsToWait)
                    {
                        s_forcePendingReadsToWaitForUser = false;
                    }

                    AddError(new SqlError(errorCode, 0x00, TdsEnums.FATAL_ERROR_CLASS, _parser.Server, string.Empty, string.Empty, 0));
                    try
                    {
                        ThrowExceptionAndWarning();
                    }
                    catch (Exception ex)
                    {
                        networkPacketTaskSource.TrySetException(ex);
                    }
                }
            }
        }
#endif

        internal void CloneCleanupAltMetaDataSetArray()
        {
            if (_snapshot != null)
            {
                _snapshot.CloneCleanupAltMetaDataSetArray();
            }
        }

        internal sealed partial class StateSnapshot
        {
            private sealed partial class PacketData
            {
                // These are mutable so that instances can be recycled through the snapshot's
                // free list instead of allocating a new node for every packet that is appended.
                public byte[] Buffer;
                public int Read;

                public PacketData NextPacket;
                public PacketData PrevPacket;

                /// <summary>
                /// Stores the data size of the total snapshot so far so that enumeration is not needed
                /// to get the offset of the previous packet data in the stored buffer
                /// </summary>
                public int RunningDataSize;

                public PacketData(byte[] buffer, int read)
                {
                    // Delegate so that a freshly allocated node and a recycled one are initialized
                    // by exactly one piece of code. Keeping these paths separate is how the
                    // RunningDataSize reset was missed previously.
                    Initialize(buffer, read);
                }

                /// <summary>
                /// Re-initializes an instance taken from the free list so that it describes a new packet.
                /// </summary>
                public void Initialize(byte[] buffer, int read)
                {
                    Buffer = buffer;
                    Read = read;
                    NextPacket = null;
                    PrevPacket = null;
                    RunningDataSize = 0;
                    ResetDebugState();
                }

                /// <summary>
                /// Releases all references held by this instance before it is placed on the free list
                /// so that recycling a node cannot keep a packet buffer alive.
                /// </summary>
                public void Reset()
                {
                    Buffer = null;
                    Read = 0;
                    NextPacket = null;
                    PrevPacket = null;
                    RunningDataSize = 0;
                    ResetDebugState();
                }

                public int PacketID => Packet.GetIDFromHeader(Buffer.AsSpan(0, TdsEnums.HEADER_LEN));

                internal int GetPacketDataOffset()
                {
                    int previous = 0;
                    if (PrevPacket != null)
                    {
                        previous = PrevPacket.RunningDataSize;
                    }
                    return previous;
                }
                internal int GetPacketDataSize()
                {
                    int previous = 0;
                    if (PrevPacket != null)
                    {
                        previous = PrevPacket.RunningDataSize;
                    }
                    return Math.Max(RunningDataSize - previous, 0);
                }

                internal void SetDebugStack(string value) => SetDebugStackImpl(value);
                internal void SetDebugPacketId(int value) => SetDebugPacketIdImpl(value);
                internal void SetDebugDataHash() => SetDebugDataHashImpl();

                internal void CheckDebugDataHash() => CheckDebugDataHashImpl();

                internal void ResetDebugState() => ResetDebugStateImpl();

                partial void SetDebugStackImpl(string value);
                partial void SetDebugPacketIdImpl(int value);
                partial void SetDebugDataHashImpl();
                partial void CheckDebugDataHashImpl();
                partial void ResetDebugStateImpl();
            }

#if DEBUG
            [DebuggerDisplay("{ToString(),nq}")]
            [DebuggerTypeProxy(typeof(PacketDataDebugView))]
            private sealed partial class PacketData
            {
                internal sealed class PacketDataDebugView
                {
                    private readonly PacketData _data;

                    public PacketDataDebugView(PacketData data)
                    {
                        if (data == null)
                        {
                            throw new ArgumentNullException(nameof(data));
                        }

                        _data = data;
                    }

                    public string Type {

                        get
                        {
                            if (_data != null && _data.Buffer!=null)
                            {
                                switch (_data.Buffer[0])
                                {
                                    case 1: return nameof(TdsEnums.MT_SQL);
                                    case 2: return nameof(TdsEnums.MT_LOGIN);
                                    case 3: return nameof(TdsEnums.MT_RPC);
                                    case 4: return nameof(TdsEnums.MT_TOKENS);
                                    case 5: return nameof(TdsEnums.MT_BINARY);
                                    case 6: return nameof(TdsEnums.MT_ATTN);
                                    case 7: return nameof(TdsEnums.MT_BULK);
                                    case 8: return nameof(TdsEnums.MT_FEDAUTH);
                                    case 9: return nameof(TdsEnums.MT_CLOSE);
                                    case 10: return nameof(TdsEnums.MT_ERROR);
                                    case 11: return nameof(TdsEnums.MT_ACK);
                                    case 12: return nameof(TdsEnums.MT_ECHO);
                                    case 13: return nameof(TdsEnums.MT_LOGOUT);
                                    case 14: return nameof(TdsEnums.MT_TRANS);
                                    case 15: return nameof(TdsEnums.MT_OLEDB);
                                    case 16: return nameof(TdsEnums.MT_LOGIN7);
                                    case 17: return nameof(TdsEnums.MT_SSPI);
                                    case 18: return nameof(TdsEnums.MT_PRELOGIN);
                                    default: return _data.Buffer[0].ToString("X2");
                                }
                            }
                            return "";
                        }
                    }

                    public string Status
                    {
                        get
                        {
                            if (_data != null && _data.Buffer != null && _data.Buffer.Length > 1)
                            {
                                int status = Packet.GetStatusFromHeader(_data.Buffer);
                                StringBuilder buffer = new StringBuilder(10);

                                if ((status & TdsEnums.ST_EOM) == TdsEnums.ST_EOM)
                                {
                                    if (buffer.Length > 0)
                                    {
                                        buffer.Append(',');
                                    }
                                    buffer.Append(nameof(TdsEnums.ST_EOM));
                                }
                                if ((status & TdsEnums.ST_AACK) == TdsEnums.ST_AACK)
                                {
                                    if (buffer.Length > 0)
                                    {
                                        buffer.Append(',');
                                    }
                                    buffer.Append(nameof(TdsEnums.ST_AACK));
                                }
                                if ((status & TdsEnums.ST_BATCH) == TdsEnums.ST_BATCH)
                                {
                                    if (buffer.Length > 0)
                                    {
                                        buffer.Append(',');
                                    }
                                    buffer.Append(nameof(TdsEnums.ST_BATCH));
                                }
                                if ((status & TdsEnums.ST_RESET_CONNECTION) == TdsEnums.ST_RESET_CONNECTION)
                                {
                                    if (buffer.Length > 0)
                                    {
                                        buffer.Append(',');
                                    }
                                    buffer.Append(nameof(TdsEnums.ST_RESET_CONNECTION));
                                }
                                if ((status & TdsEnums.ST_RESET_CONNECTION_PRESERVE_TRANSACTION) == TdsEnums.ST_RESET_CONNECTION_PRESERVE_TRANSACTION)
                                {
                                    if (buffer.Length > 0)
                                    {
                                        buffer.Append(',');
                                    }
                                    buffer.Append(nameof(TdsEnums.ST_RESET_CONNECTION_PRESERVE_TRANSACTION));
                                }

                                return buffer.ToString();
                            }

                            return "";
                        }
                    }

                    public int Length => _data.DataLength;

                    public int Spid => _data.SPID;

                    public int PacketID => _data.PacketID;

                    public ReadOnlySpan<byte> HeaderBytes => _data.GetHeaderSpan();

                    public ReadOnlySpan<byte> Data => _data.Buffer.AsSpan(TdsEnums.HEADER_LEN);

                    public int RunningDataSize => _data.RunningDataSize;

                    public PacketData NextPacket => _data.NextPacket;
                    public PacketData PrevPacket => _data.PrevPacket;
                }

                [System.Runtime.CompilerServices.InlineArray(16)]
                private struct DebugMd5Hash
                {
                    private byte _b0;
                }

                public int DebugPacketId;
                public string Stack;
                private DebugMd5Hash _hash;
                private bool _hasHash;

                public int SPID => Packet.GetSpidFromHeader(Buffer.AsSpan(0, TdsEnums.HEADER_LEN));

                public bool IsEOM => Packet.GetIsEOMFromHeader(Buffer.AsSpan(0, TdsEnums.HEADER_LEN));

                public int DataLength => Packet.GetDataLengthFromHeader(Buffer.AsSpan(0, TdsEnums.HEADER_LEN));

                public ReadOnlySpan<byte> GetHeaderSpan() => Buffer.AsSpan(0, TdsEnums.HEADER_LEN);

                partial void SetDebugStackImpl(string value) => Stack = value;

                partial void SetDebugPacketIdImpl(int value) => DebugPacketId = value;

                partial void ResetDebugStateImpl()
                {
                    DebugPacketId = 0;
                    Stack = null;
                    _hasHash = false;
                }

                partial void SetDebugDataHashImpl()
                {
                    if (Buffer != null)
                    {
                        MD5.HashData(Buffer.AsSpan(0, Read), _hash);
                        _hasHash = true;
                    }
                    else
                    {
                        _hasHash = false;
                    }
                }

                partial void CheckDebugDataHashImpl()
                {
                    if (!_hasHash)
                    {
                        if (Buffer != null && Read > 0)
                        {
                            throw new InvalidOperationException(StringsHelper.GetString(Strings.SQL_PacketHashNullWithNonNullBuffer));
                        }
                    }
                    else
                    {
                        Span<byte> checkHash = stackalloc byte[MD5.HashSizeInBytes];
                        MD5.HashData(Buffer.AsSpan(0, Read), checkHash);
                        if (!((ReadOnlySpan<byte>)_hash).SequenceEqual(checkHash))
                        {
                            throw new InvalidOperationException(StringsHelper.GetString(Strings.SQL_PacketHashMismatch));
                        }
                    }
                }

                public override string ToString()
                {
                    return $"{PacketID}({GetPacketDataOffset()},{GetPacketDataSize()})";
                }
            }
#endif

            private sealed class StateObjectData
            {
                private int _inBytesUsed;
                private int _inBytesPacket;
                private byte _messageStatus;
                internal NullBitmap _nullBitmapInfo;
                private TdsColumnMetadataToken _cleanupMetaData;
                internal TdsAltMetadataCollection _cleanupAltMetaDataSetArray;
                private SnapshottedStateFlags _state;
                private ulong _longLen;
                private ulong _longLenLeft;

                internal void Capture(TdsParserStateObject stateObj, bool trackStack = true)
                {
                    _inBytesUsed = stateObj._inBytesUsed;
                    _inBytesPacket = stateObj._inBytesPacket;
                    _messageStatus = stateObj._messageStatus;
                    _nullBitmapInfo = stateObj._nullBitmapInfo; // _nullBitmapInfo must be cloned before it is updated
                    _longLen = stateObj._longlen;
                    _longLenLeft = stateObj._longlenleft;
                    _cleanupMetaData = stateObj._cleanupMetaData;
                    _cleanupAltMetaDataSetArray = stateObj._cleanupAltMetaDataSetArray; // _cleanupAltMetaDataSetArray must be cloned before it is updated
                    _state = stateObj._snapshottedState;
#if DEBUG
                    if (trackStack)
                    {
                        stateObj._lastStack = null;
                    }
                    Debug.Assert(stateObj._bTmpRead == 0, "Has partially read data when snapshot taken");
                    Debug.Assert(stateObj._partialHeaderBytesRead == 0, "Has partially read header when snapshot taken");
#endif
                }

                internal void Clear(TdsParserStateObject stateObj, bool trackStack = true)
                {
                    _inBytesUsed = 0;
                    _inBytesPacket = 0;
                    _messageStatus = 0;
                    _nullBitmapInfo = default;
                    _longLen = 0;
                    _longLenLeft = 0;
                    _cleanupMetaData = null;
                    _cleanupAltMetaDataSetArray = null;
                    _state = SnapshottedStateFlags.None;
#if DEBUG
                    if (trackStack)
                    {
                        stateObj._lastStack = null;
                    }
#endif
                }

                internal void Restore(TdsParserStateObject stateObj)
                {
                    stateObj._inBytesUsed = _inBytesUsed;
                    stateObj._inBytesPacket = _inBytesPacket;
                    stateObj._messageStatus = _messageStatus;
                    stateObj._nullBitmapInfo = _nullBitmapInfo;
                    stateObj._cleanupMetaData = _cleanupMetaData;
                    stateObj._cleanupAltMetaDataSetArray = _cleanupAltMetaDataSetArray;

                    // Make sure to go through the appropriate increment/decrement methods if changing HasOpenResult
                    if (!stateObj.HasOpenResult && ((_state & SnapshottedStateFlags.OpenResult) == SnapshottedStateFlags.OpenResult))
                    {
                        stateObj.IncrementAndObtainOpenResultCount(stateObj._executedUnderTransaction);
                    }
                    else if (stateObj.HasOpenResult && ((_state & SnapshottedStateFlags.OpenResult) != SnapshottedStateFlags.OpenResult))
                    {
                        stateObj.DecrementOpenResultCount();
                    }
                    //else _stateObj._hasOpenResult is already == _snapshotHasOpenResult
                    stateObj._snapshottedState = _state;

                    // reset plp state
                    stateObj._longlen = _longLen;
                    stateObj._longlenleft = _longLenLeft;

                    // Reset partially read state (these only need to be maintained if doing async without snapshot)
                    stateObj._bTmpRead = 0;
                    stateObj._partialHeaderBytesRead = 0;
                }
            }

            private TdsParserStateObject _stateObj;
            private StateObjectData _replayStateData;
            private StateObjectData _continueStateData;

            internal object _storage;
            internal bool _continueRequested;

            private PacketData _lastPacket;
            private PacketData _firstPacket;
            private PacketData _current;
            private PacketData _continuePacket;

            /// <summary>
            /// Head of a free list of <see cref="PacketData"/> instances, linked through
            /// <see cref="PacketData.NextPacket"/>. A snapshot is taken and released for every async
            /// continuation, so recycling these nodes avoids allocating one per packet per replay.
            /// The list is bounded so that an unusually long replay cannot retain nodes indefinitely.
            /// </summary>
            private PacketData _sparePackets;
            private int _sparePacketCount;

            /// <summary>
            /// Upper bound on the free list. The value is empirical rather than derived: most
            /// snapshots hold a single packet, so even a one entry list removes the bulk of the
            /// allocations, and a larger bound only helps reads that span several packets such as
            /// large rows or XML and binary columns. 16 was the point past which the read
            /// benchmarks stopped improving. The cost is bounded at roughly 900 bytes retained per
            /// state object, and the parked nodes hold no buffer references.
            /// </summary>
            private const int MaxSparePacketCount = 16;

#if DEBUG
            private int _packetCounter;
            private int _rollingPend = 0;
            private int _rollingPendCount = 0;

            internal bool DoPend()
            {
                if (s_failAsyncPends || !s_forceAllPends)
                {
                    return false;
                }

                if (_rollingPendCount == _rollingPend)
                {
                    _rollingPend++;
                    _rollingPendCount = 0;
                    return true;
                }

                _rollingPendCount++;
                return false;
            }

            internal void AssertCurrent()
            {
                Debug.Assert(_current == _lastPacket);
            }

            internal void CheckStack(string trace)
            {
                PacketData prev = _current?.PrevPacket;
                if (prev.Stack == null)
                {
                    prev.Stack = trace;
                }
                else
                {
                    Debug.Assert(_stateObj._permitReplayStackTraceToDiffer || prev.Stack == trace, "The stack trace on subsequent replays should be the same");
                }
            }

#endif
            public bool ContinueEnabled => _continueRequested && !LocalAppContextSwitches.UseCompatibilityAsyncBehaviour;
            internal bool HasNoStorage => _storage == null;
            internal bool ContainsBuffer(byte[] buffer)
            {
                if (buffer == null)
                {
                    return false;
                }

                for (PacketData current = _firstPacket; current != null; current = current.NextPacket)
                {
                    if (ReferenceEquals(current.Buffer, buffer))
                    {
                        return true;
                    }
                }

                return false;
            }
            internal bool CanAdvanceToCurrentPacket => CanAdvanceToCurrentPacketCore(allowSamePacket: false);
            internal bool CanAdvanceToCurrentPacketCore(bool allowSamePacket) =>
                _firstPacket != null &&
                _current != null &&
                ReferenceEquals(_current, _lastPacket) &&
                (allowSamePacket || !ReferenceEquals(_firstPacket, _lastPacket)) &&
                _storage == null;

            internal void CloneNullBitmapInfo()
            {
                if (_stateObj._nullBitmapInfo.ReferenceEquals(_replayStateData?._nullBitmapInfo ?? default))
                {
                    _stateObj._nullBitmapInfo = _stateObj._nullBitmapInfo.Clone();
                }
            }

            internal void CloneCleanupAltMetaDataSetArray()
            {
                if (_stateObj._cleanupAltMetaDataSetArray != null && object.ReferenceEquals(_replayStateData?._cleanupAltMetaDataSetArray ?? default, _stateObj._cleanupAltMetaDataSetArray))
                {
                    _stateObj._cleanupAltMetaDataSetArray = (TdsAltMetadataCollection)_stateObj._cleanupAltMetaDataSetArray.Clone();
                }
            }

            internal void AppendPacketData(byte[] buffer, int read)
            {
                Debug.Assert(buffer != null, "packet data cannot be null");
                Debug.Assert(LocalAppContextSwitches.UseCompatibilityProcessSni || read >= TdsEnums.HEADER_LEN, "minimum packet length is TdsEnums.HEADER_LEN");
                Debug.Assert(LocalAppContextSwitches.UseCompatibilityProcessSni || TdsEnums.HEADER_LEN + Packet.GetDataLengthFromHeader(buffer) == read, "partially read packets cannot be appended to the snapshot");
#if DEBUG
                for (PacketData current = _firstPacket; current != null; current = current.NextPacket)
                {
                    if (ReferenceEquals(current.Buffer, buffer))
                    {
                        // multiple packets are permitted to be in the same buffer because of partial packets
                        // but their contents cannot overlap
                        if ((current.Read + current.DataLength) > read)
                        {
                            Debug.Fail("duplicate or overlapping packet appended to snapshot");
                        }
                    }
                }
#endif
                PacketData packetData = RentPacket(buffer, read);
#if DEBUG
                packetData.SetDebugStack(_stateObj._lastStack);
                packetData.SetDebugPacketId(Interlocked.Increment(ref _packetCounter));
                packetData.SetDebugDataHash();
#endif
                if (_firstPacket is null)
                {
                    _firstPacket = packetData;
                }
                else
                {
                    _lastPacket.NextPacket = packetData;
                    packetData.PrevPacket = _lastPacket;
                }
                _lastPacket = packetData;
            }

            internal bool MoveNext()
            {
                bool retval = false;
                SnapshotStatus moveToMode = SnapshotStatus.ReplayRunning;
                bool moved = false;
                if (_current == null)
                {
                    _current = _firstPacket;
                    moveToMode = SnapshotStatus.ReplayStarting;
                    moved = true;
                }
                else if (_current.NextPacket != null)
                {
                    if (_stateObj._snapshotStatus == SnapshotStatus.ContinueRunning)
                    {
                        moveToMode = SnapshotStatus.ContinueRunning;
                    }
                    _current = _current.NextPacket;
                    moved = true;
                }

                if (moved)
                {
                    _stateObj.SetBuffer(_current.Buffer, 0, _current.Read);
                    _stateObj._snapshotStatus = moveToMode;
                    retval = true;
                }

                return retval;
            }

            internal void MoveToStart()
            {
                // go back to the beginning
                _continuePacket = null;
                _current = null;
                MoveNext();
                _replayStateData.Restore(_stateObj);
                _stateObj.AssertValidState();
            }

            internal bool MoveToContinue()
            {
                if (ContinueEnabled)
                {
                    if (_continuePacket != null && _continuePacket.NextPacket == _current)
                    {
                        _continueStateData.Restore(_stateObj);
                        _stateObj.SetBuffer(_current.Buffer, 0, _current.Read);
                        _stateObj._snapshotStatus = SnapshotStatus.ContinueRunning;
                        _stateObj.AssertValidState();
                        return true;
                    }
                }
                return false;
            }

            internal void CaptureAsStart(TdsParserStateObject stateObj)
            {
                // Note this also clears _continuePacket, which the assignments this replaced did
                // not. Every path into here runs Clear() first so the chain is already empty in
                // practice, but routing through ClearPackets keeps the invariant that no field can
                // still reference a node once one has been parked on the free list.
                ClearPackets();

                _stateObj = stateObj;
                _replayStateData ??= new StateObjectData();
                _replayStateData.Capture(stateObj);
#if DEBUG
                _rollingPend = 0;
                _rollingPendCount = 0;
                stateObj._lastStack = null;
                Debug.Assert(stateObj._bTmpRead == 0, "Has partially read data when snapshot taken");
                Debug.Assert(stateObj._partialHeaderBytesRead == 0, "Has partially read header when snapshot taken");
#endif

                AppendPacketData(stateObj._inBuff, stateObj._inBytesRead);
            }

            internal void CaptureAsContinue(TdsParserStateObject stateObj)
            {
                if (ContinueEnabled)
                {
                    Debug.Assert(_stateObj == stateObj);
                    Debug.Assert(_stateObj._bTmpRead == 0);
                    if (_current is not null)
                    {
                        _continueStateData ??= new StateObjectData();
                        _continueStateData.Capture(stateObj, trackStack: false);
                        _continuePacket = _current;
                    }
                }
            }

            internal void RequestContinue(bool value)
            {
                _continueRequested = value;
            }

            internal void SetPacketDataSize(int size)
            {
                PacketData target = _current;
                // special case for the start of a snapshot when we expect to have only a single packet
                // but have no current packet because we haven't started to replay yet.
                if (
                    target == null &&
                    _firstPacket != null &&
                    _firstPacket == _lastPacket
                )
                {
                    target = _firstPacket;
                }

                if (target == null)
                {
                    throw new InvalidOperationException();
                }
                int total = 0;
                if (target.PrevPacket != null)
                {
                    total = target.PrevPacket.RunningDataSize;
                }
                target.RunningDataSize = total + size;
            }

            internal void SetPacketRunningDataSize(int cumulativeSize)
            {
                PacketData target = _current;
                if (
                    target == null &&
                    _firstPacket != null &&
                    _firstPacket == _lastPacket
                )
                {
                    target = _firstPacket;
                }

                if (target == null)
                {
                    throw new InvalidOperationException();
                }

                target.RunningDataSize = cumulativeSize;
            }

            internal void ClearPacketDataSize()
            {
                PacketData current = _firstPacket;
                while (current != null)
                {
                    current.RunningDataSize = 0;
                    current = current.NextPacket;
                }
            }

            internal int GetPacketDataOffset()
            {
                int offset = 0;
                if (_current != null)
                {
                    offset = _current.GetPacketDataOffset();
                }
                return offset;
            }

            internal int GetPacketDataSize()
            {
                int offset = 0;
                if (_current != null)
                {
                    offset = _current.GetPacketDataSize();
                }
                return offset;
            }

            internal int GetPacketID()
            {
                int id = 0;
                if (_current != null)
                {
                    id = _current.PacketID;
                }
                return id;
            }

            internal void Clear()
            {
                ClearPackets();
                ClearState();
            }

            private void ClearPackets()
            {
                TdsParserStateObject stateObj = _stateObj;
                PacketData current = _firstPacket;

                _firstPacket = null;
                _lastPacket = null;
                _continuePacket = null;
                _current = null;

                // Every field that can reference a node is cleared above before any node is parked,
                // so nothing on the free list can also be reachable from the live chain.
                while (current != null)
                {
                    PacketData next = current.NextPacket;
                    byte[] buffer = current.Buffer;
                    if (stateObj != null && buffer != null)
                    {
                        stateObj.ReturnSpareInBuffer(buffer);
                    }
                    if (!ReturnPacket(current))
                    {
                        current.Reset();
                    }
                    current = next;
                }
            }

            /// <summary>
            /// Places a <see cref="PacketData"/> on the free list when there is room for it, clearing
            /// every field first so a recycled node cannot carry stale state, or a reference to a
            /// packet buffer, into its next use. Returns false once the list is full, in which case
            /// the node is left to the garbage collector.
            /// </summary>
            private bool ReturnPacket(PacketData packet)
            {
                if (_sparePacketCount >= MaxSparePacketCount)
                {
                    return false;
                }

                // Reset must run before the node is linked in: NextPacket is reused as the free
                // list link, so clearing it afterwards would truncate the list.
                packet.Reset();
                packet.NextPacket = _sparePackets;
                _sparePackets = packet;
                _sparePacketCount++;
                return true;
            }

            /// <summary>
            /// Takes a <see cref="PacketData"/> from the free list, or allocates one when the list is empty.
            /// </summary>
            private PacketData RentPacket(byte[] buffer, int read)
            {
                PacketData packetData = _sparePackets;
                if (packetData == null)
                {
                    return new PacketData(buffer, read);
                }

                // Read the link before Initialize clears NextPacket.
                _sparePackets = packetData.NextPacket;
                _sparePacketCount--;
                packetData.Initialize(buffer, read);
                return packetData;
            }

            private void ClearState()
            {
                _storage = null;
                _continueRequested = false;
                _replayStateData.Clear(_stateObj);
                _continueStateData?.Clear(_stateObj, trackStack: false);
#if DEBUG
                _rollingPend = 0;
                _rollingPendCount = 0;
                _stateObj._lastStack = null;
                _packetCounter = 0;
#endif
                _stateObj = null;
            }
        }
    }
}
