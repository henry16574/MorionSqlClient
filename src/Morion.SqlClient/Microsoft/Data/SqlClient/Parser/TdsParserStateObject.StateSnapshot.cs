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
