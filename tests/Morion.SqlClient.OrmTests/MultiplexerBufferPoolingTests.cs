using System;
using System.Buffers.Binary;
using System.Reflection;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 TdsParserStateObject.Multiplexer 之 POH 固定緩衝池、雙槽 Packet 回收、_packetSize 不變式與例外安全。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class MultiplexerBufferPoolingTests
{
    private static readonly FieldInfo s_partialPacketField = typeof(TdsParserStateObject).GetField("_partialPacket", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_sparePacket0Field = typeof(TdsParserStateObject).GetField("_sparePacket0", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_sparePacket1Field = typeof(TdsParserStateObject).GetField("_sparePacket1", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_spareInBuffersField = typeof(TdsParserStateObject).GetField("_spareInBuffers", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_spareInBufferCountField = typeof(TdsParserStateObject).GetField("_spareInBufferCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_snapshotField = typeof(TdsParserStateObject).GetField("_snapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_appendSliceMethod = typeof(TdsParserStateObject).GetMethod("AppendSliceToPartialPacket", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_setPartialPacketMethod = typeof(TdsParserStateObject).GetMethod("SetPartialPacket", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_normalizeInBuffMethod = typeof(TdsParserStateObject).GetMethod("NormalizeInBufferToPacketSize", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_multiplexPacketsMethod = typeof(TdsParserStateObject).GetMethod("MultiplexPackets", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private LocalAppContextSwitches.SwitchValue _savedCompatSwitch;

    [TestInitialize]
    public void Setup()
    {
        _savedCompatSwitch = LocalAppContextSwitches.s_useCompatibilityProcessSni;
        LocalAppContextSwitches.s_useCompatibilityProcessSni = LocalAppContextSwitches.SwitchValue.False;
    }

    [TestCleanup]
    public void Cleanup()
    {
        LocalAppContextSwitches.s_useCompatibilityProcessSni = _savedCompatSwitch;
    }

    #region 測試輔助型別與封包建構

    private sealed class ProbeMuxStateObject : TdsParserStateObject
    {
        private byte[] _nextPacketData = Array.Empty<byte>();
        public ProbeMuxStateObject(TdsParser parser) : base(parser) => SniContext = SniContext.Snix_Read;
        public void SetNextPacketData(byte[] data) => _nextPacketData = data;
        internal override uint Status => TdsEnums.SNI_SUCCESS;
        internal override Guid? SessionId => Guid.Empty;
        internal override SessionHandle SessionHandle => default;
        protected override PacketHandle EmptyReadPacket => default;
        protected override void CreateSessionHandle(TdsParserStateObject physicalConnection, bool async) { }
        internal override void AssignPendingDNSInfo(string userProtocol, string DNSCacheKey, ref SQLDNSInfo pendingDNSInfo) { }
        internal override uint EnableSsl(ref uint info, bool tlsFirst, string serverCertificateFilename, EncryptionInfoAccumulator encryptionInfo) => TdsEnums.SNI_SUCCESS;
        internal override uint CheckConnection() => TdsEnums.SNI_SUCCESS;
        internal override PacketHandle GetResetWritePacket(int dataSize) => default;
        internal override PacketHandle CreateAndSetAttentionPacket() => default;
        internal override void SetPacketData(PacketHandle packet, byte[] buffer, int bytesUsed) { }
        protected override bool CheckPacket(PacketHandle packet, TaskCompletionSource<object> source) => true;
        internal override void Dispose() { }
        internal override bool IsFailedHandle() => false;
        internal override bool IsPacketEmpty(PacketHandle readPacket) => true;
        internal override void ReleasePacket(PacketHandle syncReadPacket) { }
        internal override PacketHandle ReadSyncOverAsync(int timeoutRemaining, out uint error) { error = TdsEnums.SNI_ERROR; return default; }
        internal override uint WritePacket(PacketHandle packet, bool sync) => TdsEnums.SNI_SUCCESS;
        internal override PacketHandle AddPacketToPendingList(PacketHandle packet) => packet;
        protected override void RemovePacketFromPendingList(PacketHandle pointer) { }
        internal override void ClearAllWritePackets() { }
        internal override bool IsValidPacket(PacketHandle packetPointer) => false;
        internal override PacketHandle ReadAsync(SessionHandle handle, out uint error) { error = TdsEnums.SNI_ERROR; return default; }
        internal override uint SniGetConnectionId(ref Guid clientConnectionId) => TdsEnums.SNI_SUCCESS;
        internal override uint WaitForSSLHandShakeToComplete(out SslProtocols protocolVersion) { protocolVersion = SslProtocols.None; return TdsEnums.SNI_SUCCESS; }
        internal override uint DisableSsl() => TdsEnums.SNI_SUCCESS;
        internal override SspiContextProvider CreateSspiContextProvider() => null!;
        internal override uint EnableMars(ref uint info) => TdsEnums.SNI_SUCCESS;
        internal override uint PostReadAsyncForMars(TdsParserStateObject physicalStateObject) => TdsEnums.SNI_SUCCESS;
        internal override uint SetConnectionBufferSize(ref uint unsignedPacketSize) => TdsEnums.SNI_SUCCESS;
        internal override void DisposePacketCache() { }
        internal override SniErrorDetails GetErrorDetails() => throw new InvalidOperationException("probe-error");
        protected override void FreeGcHandle(int remaining, bool release) { }
        internal override void CreatePhysicalSNIHandle(string serverName, TimeoutTimer timeout, out byte[] instanceName, out ResolvedServerSpn resolvedSpn, bool flushCache, bool async, bool fParallel, TransparentNetworkResolutionState transparentNetworkResolutionState, int totalTimeout, SqlConnectionIPAddressPreference iPAddressPreference, string cachedFQDN, ref SQLDNSInfo pendingDNSInfo, string serverSPN, bool isIntegratedSecurity, bool tlsFirst, string hostNameInCertificate, string serverCertificateFilename) { instanceName = Array.Empty<byte>(); resolvedSpn = default; }
        protected override uint SniPacketGetData(PacketHandle packet, byte[] _inBuff, ref uint dataSize)
        {
            _nextPacketData.AsSpan().CopyTo(_inBuff);
            dataSize = (uint)_nextPacketData.Length;
            return TdsEnums.SNI_SUCCESS;
        }
    }

    private static byte[] CreateTdsPacket(byte type, byte status, byte packetId, int payloadLength, byte fillValue)
    {
        int totalLength = TdsEnums.HEADER_LEN + payloadLength;
        byte[] packet = new byte[totalLength];
        packet[0] = type;
        packet[1] = status;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)totalLength);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 0);
        packet[6] = packetId;
        packet[7] = 0;
        packet.AsSpan(TdsEnums.HEADER_LEN, payloadLength).Fill(fillValue);
        return packet;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int total = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            total += parts[i].Length;
        }

        byte[] result = new byte[total];
        int offset = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i].CopyTo(result, offset);
            offset += parts[i].Length;
        }

        return result;
    }

    private static bool IsPohPinnedBuffer(byte[] buffer) => GC.GetGeneration(buffer) == GC.MaxGeneration;

    private static int GetSpareInBufferCount(TdsParserStateObject stateObj) => (int)s_spareInBufferCountField.GetValue(stateObj)!;

    private static bool SpareInBuffersContain(TdsParserStateObject stateObj, byte[] target)
    {
        var spare = (byte[]?[]?)s_spareInBuffersField.GetValue(stateObj);
        if (spare == null)
        {
            return false;
        }

        int count = GetSpareInBufferCount(stateObj);
        for (int i = 0; i < count; i++)
        {
            if (ReferenceEquals(spare[i], target))
            {
                return true;
            }
        }

        return false;
    }

    #endregion

    #region MultiplexPackets CreatedBy(1..6) 與 POH 固定緩衝驗證

    /// <summary>驗證當 _partialPacket 內含完整封包加尾端殘留資料時（CreatedBy 1），多工器會以 POH 固定緩衝建立剩餘封包。</summary>
    [TestMethod]
    public void Given_CompletePartialPacketWithTail_When_ProcessSniSliceSplitsRemainder_Then_CreatesPohPinnedRemainderBuffer()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 1, 8, 0x11), p2 = CreateTdsPacket(0x04, 0x01, 2, 8, 0x22), combined = Concat(p1, p2);
        // 保持 DataLength 為 UnknownDataLength，強制走 MultiplexPackets 的 CreatedBy(1) 分支
        s_partialPacketField.SetValue(stateObj, new Packet { Buffer = combined, CurrentLength = combined.Length, DataLength = Packet.UnknownDataLength });

        // Act
        Packet? remainder; bool isPoh = false; byte[]? tailBytes = null;
#if DEBUG
        int createdBy = 0;
#endif
        try
        {
            stateObj.ProcessSniSlice(Array.Empty<byte>(), 0, 0);
            remainder = stateObj.PartialPacket;
            if (remainder != null) {
#if DEBUG
                createdBy = remainder.CreatedBy;
#endif
                isPoh = IsPohPinnedBuffer(remainder.Buffer); tailBytes = remainder.Buffer.AsSpan(0, remainder.CurrentLength).ToArray();
            }
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsNotNull(remainder);
#if DEBUG
        Assert.AreEqual(1, createdBy);
#endif
        Assert.IsTrue(isPoh); Assert.AreEqual(p1.Length, stateObj._inBytesRead); CollectionAssert.AreEqual(p2, tailBytes);
    }

    /// <summary>驗證當輸入切片補齊前一個未完封包並剛好攜帶另一個完整封包時（CreatedBy 2），剩餘封包直接重用 POH 輸入緩衝。</summary>
    [TestMethod]
    public void Given_PartialHeader_When_SliceCompletesPartialAndContainsExactNextPacket_Then_ReusesPohInputBufferForRemainder()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 1, 8, 0x33), p2 = CreateTdsPacket(0x04, 0x01, 2, 8, 0x44);
        byte[] suffixPlusP2 = Concat(p1.AsSpan(6).ToArray(), p2), initial = p1.AsSpan(0, 6).ToArray();
        stateObj.ProcessSniSlice(initial, 0, initial.Length);
        byte[] inputBefore = stateObj.CurrentInBuffer;

        // Act
        Packet? remainder; bool reusedInput = false, isPoh = false; byte[]? tailBytes = null;
#if DEBUG
        int createdBy = 0;
#endif
        try
        {
            stateObj.ProcessSniSlice(suffixPlusP2, 0, suffixPlusP2.Length);
            remainder = stateObj.PartialPacket;
            if (remainder != null) {
#if DEBUG
                createdBy = remainder.CreatedBy;
#endif
                reusedInput = ReferenceEquals(remainder.Buffer, inputBefore); isPoh = IsPohPinnedBuffer(remainder.Buffer);
                tailBytes = remainder.Buffer.AsSpan(0, remainder.CurrentLength).ToArray();
            }
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsNotNull(remainder);
#if DEBUG
        Assert.AreEqual(2, createdBy);
#endif
        Assert.IsTrue(reusedInput); Assert.IsTrue(isPoh); Assert.AreEqual(p1.Length, stateObj._inBytesRead); CollectionAssert.AreEqual(p2, tailBytes);
    }

    /// <summary>驗證當輸入切片含有標頭但酬載不完整時（CreatedBy 3），剩餘封包直接重用 POH 輸入緩衝且保留已讀長度。</summary>
    [TestMethod]
    public void Given_EmptyState_When_ProcessSniSliceReceivesIncompletePayload_Then_StoresPohPinnedPartialPacket()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] partial = CreateTdsPacket(0x04, 0x01, 1, 32, 0x55).AsSpan(0, 20).ToArray(), inputBefore = stateObj.CurrentInBuffer;

        // Act
        Packet? remainder; bool reusedInput = false, isPoh = false; int currentLen = 0, dataLen = 0;
#if DEBUG
        int createdBy = 0;
#endif
        try
        {
            stateObj.ProcessSniSlice(partial, 0, partial.Length);
            remainder = stateObj.PartialPacket;
            if (remainder != null) {
#if DEBUG
                createdBy = remainder.CreatedBy;
#endif
                reusedInput = ReferenceEquals(remainder.Buffer, inputBefore); isPoh = IsPohPinnedBuffer(remainder.Buffer);
                currentLen = remainder.CurrentLength; dataLen = remainder.DataLength;
            }
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsNotNull(remainder);
#if DEBUG
        Assert.AreEqual(3, createdBy);
#endif
        Assert.IsTrue(reusedInput); Assert.IsTrue(isPoh); Assert.AreEqual(partial.Length, currentLen); Assert.AreEqual(32, dataLen);
    }

    /// <summary>驗證當輸入切片補齊前封包後仍帶有一個完整封包加第三個封包前綴時（CreatedBy 4），零複製重用 POH 輸入緩衝。</summary>
    [TestMethod]
    public void Given_PartialPacket_When_SliceCompletesPartialWithTwoTrailingFragments_Then_ReusesPohInputBufferZeroCopy()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 1, 8, 0x61), p2 = CreateTdsPacket(0x04, 0x00, 2, 8, 0x62);
        byte[] p3Prefix = CreateTdsPacket(0x04, 0x01, 3, 16, 0x63).AsSpan(0, 10).ToArray(), p1Prefix = p1.AsSpan(0, 5).ToArray();
        stateObj.ProcessSniSlice(p1Prefix, 0, p1Prefix.Length);
        byte[] inputBefore = stateObj.CurrentInBuffer, slice = Concat(p1.AsSpan(5).ToArray(), p2, p3Prefix);

        // Act
        Packet? remainder; bool reusedInput = false, isPoh = false; byte[]? tailBytes = null;
#if DEBUG
        int createdBy = 0;
#endif
        try
        {
            stateObj.ProcessSniSlice(slice, 0, slice.Length);
            remainder = stateObj.PartialPacket;
            if (remainder != null) {
#if DEBUG
                createdBy = remainder.CreatedBy;
#endif
                reusedInput = ReferenceEquals(remainder.Buffer, inputBefore); isPoh = IsPohPinnedBuffer(remainder.Buffer);
                tailBytes = remainder.Buffer.AsSpan(0, remainder.CurrentLength).ToArray();
            }
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsNotNull(remainder);
#if DEBUG
        Assert.AreEqual(4, createdBy);
#endif
        Assert.IsTrue(reusedInput); Assert.IsTrue(isPoh); Assert.AreEqual(p1.Length, stateObj._inBytesRead); CollectionAssert.AreEqual(Concat(p2, p3Prefix), tailBytes);
    }

    /// <summary>驗證當單一切片同時包含完整封包與後續封包資料時（CreatedBy 5），直接消費首封包並以獨立 POH 緩衝保留尾端。</summary>
    [TestMethod]
    public void Given_EmptyState_When_ProcessSniSliceReceivesCoalescedPackets_Then_ConsumesFirstAndSplitsToSeparatePohBuffer()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 1, 12, 0x71), p2 = CreateTdsPacket(0x04, 0x01, 2, 12, 0x72);
        byte[] combined = Concat(p1, p2), inputBefore = stateObj.CurrentInBuffer;

        // Act
        Packet? remainder; bool separateBuffer = false, isPoh = false; byte[]? tailBytes = null;
#if DEBUG
        int createdBy = 0;
#endif
        try
        {
            stateObj.ProcessSniSlice(combined, 0, combined.Length);
            remainder = stateObj.PartialPacket;
            if (remainder != null) {
#if DEBUG
                createdBy = remainder.CreatedBy;
#endif
                separateBuffer = !ReferenceEquals(remainder.Buffer, inputBefore); isPoh = IsPohPinnedBuffer(remainder.Buffer);
                tailBytes = remainder.Buffer.AsSpan(0, remainder.CurrentLength).ToArray();
            }
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsNotNull(remainder);
#if DEBUG
        Assert.AreEqual(5, createdBy);
#endif
        Assert.IsTrue(separateBuffer); Assert.IsTrue(isPoh); Assert.AreEqual(p1.Length, stateObj._inBytesRead); CollectionAssert.AreEqual(p2, tailBytes);
    }

    /// <summary>驗證當輸入切片少於 8 位元組 TDS 標頭時（CreatedBy 6），剩餘封包直接重用 POH 輸入緩衝。</summary>
    [TestMethod]
    public void Given_EmptyState_When_ProcessSniSliceReceivesShortHeader_Then_StoresShortFragmentInPohBuffer()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] shortFragment = new byte[] { 0x04, 0x01, 0x00, 0x10 }, inputBefore = stateObj.CurrentInBuffer;

        // Act
        Packet? remainder; bool reusedInput = false, isPoh = false; byte[]? storedBytes = null;
#if DEBUG
        int createdBy = 0;
#endif
        try
        {
            stateObj.ProcessSniSlice(shortFragment, 0, shortFragment.Length);
            remainder = stateObj.PartialPacket;
            if (remainder != null) {
#if DEBUG
                createdBy = remainder.CreatedBy;
#endif
                reusedInput = ReferenceEquals(remainder.Buffer, inputBefore); isPoh = IsPohPinnedBuffer(remainder.Buffer);
                storedBytes = remainder.Buffer.AsSpan(0, remainder.CurrentLength).ToArray();
            }
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsNotNull(remainder);
#if DEBUG
        Assert.AreEqual(6, createdBy);
#endif
        Assert.IsTrue(reusedInput);
        Assert.IsTrue(isPoh);
        CollectionAssert.AreEqual(shortFragment, storedBytes);
    }

    #endregion

    #region 穩態零配置與雙槽 Packet 回收驗證

    /// <summary>驗證暖機後連續處理單一完整封包之 ProcessSniSlice 在穩態下配置為 0 位元組。</summary>
    [TestMethod]
    public void Given_WarmedStateObject_When_ProcessSniSliceHandlesSingleCompletePackets_Then_AllocatesZeroBytes()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] packet = CreateTdsPacket(0x04, 0x01, 1, 64, 0x2A);
        stateObj.ProcessSniSlice(packet, 0, packet.Length);
        stateObj.ProcessSniSlice(packet, 0, packet.Length);

        // Act
        long allocated;
        try
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 64; i++)
            {
                stateObj.ProcessSniSlice(packet, 0, packet.Length);
            }
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(packet.Length, stateObj._inBytesRead);
    }

    /// <summary>驗證暖機後反覆執行兩封包拆分與續讀（CreatedBy 5）在穩態下配置為 0 位元組且回收同一 Packet 實例。</summary>
    [TestMethod]
    public void Given_WarmedStateObject_When_ProcessSniSliceSplitsAndConsumesCoalescedPackets_Then_AllocatesZeroBytesAndRecyclesPacket()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 1, 32, 0x31);
        byte[] p2 = CreateTdsPacket(0x04, 0x01, 2, 32, 0x32);
        byte[] combined = Concat(p1, p2);
        stateObj.ProcessSniSlice(combined, 0, combined.Length);
        Packet firstPacketInstance = stateObj.PartialPacket;
        stateObj.ProcessSniSlice(Array.Empty<byte>(), 0, 0);

        // Act
        long allocated;
        bool recycledSamePacket = false;
        try
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 64; i++)
            {
                stateObj.ProcessSniSlice(combined, 0, combined.Length);
                if (i == 0)
                {
                    recycledSamePacket = ReferenceEquals(firstPacketInstance, stateObj.PartialPacket);
                }
                stateObj.ProcessSniSlice(Array.Empty<byte>(), 0, 0);
            }
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.AreEqual(0L, allocated);
        Assert.IsTrue(recycledSamePacket);
    }

    /// <summary>驗證暖機後反覆執行跨切片組裝與尾端續接（CreatedBy 3 與 4）在穩態下配置為 0 位元組。</summary>
    [TestMethod]
    public void Given_WarmedStateObject_When_ProcessSniSliceReassemblesPartialWithTrailingFragments_Then_AllocatesZeroBytes()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 1, 16, 0x41);
        byte[] p2 = CreateTdsPacket(0x04, 0x00, 2, 16, 0x42);
        byte[] p3 = CreateTdsPacket(0x04, 0x01, 3, 16, 0x43);
        byte[] firstSlice = p1.AsSpan(0, 6).ToArray();
        byte[] secondSlice = Concat(p1.AsSpan(6).ToArray(), p2, p3.AsSpan(0, 10).ToArray());
        byte[] thirdSlice = p3.AsSpan(10).ToArray();

        // 暖機兩輪以填滿雙槽 Packet 與備用 POH 緩衝池
        for (int i = 0; i < 2; i++)
        {
            stateObj.ProcessSniSlice(firstSlice, 0, firstSlice.Length);
            stateObj.ProcessSniSlice(secondSlice, 0, secondSlice.Length);
            stateObj.ProcessSniSlice(Array.Empty<byte>(), 0, 0);
            stateObj.ProcessSniSlice(thirdSlice, 0, thirdSlice.Length);
        }

        // Act
        long allocated;
        try
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 32; i++)
            {
                stateObj.ProcessSniSlice(firstSlice, 0, firstSlice.Length);
                stateObj.ProcessSniSlice(secondSlice, 0, secondSlice.Length);
                stateObj.ProcessSniSlice(Array.Empty<byte>(), 0, 0);
                stateObj.ProcessSniSlice(thirdSlice, 0, thirdSlice.Length);
            }
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(p3.Length, stateObj._inBytesRead);
    }

    #endregion

    #region _packetSize 不變式、超大擴容回收與小於需求緩衝保護

    /// <summary>驗證當 AppendSliceToPartialPacket 將 _partialPacket 緩衝擴容超過 _packetSize 後，GetPacketSize() 維持原值且後續讀取會回收為標準大小並捨棄超大緩衝。</summary>
    [TestMethod]
    public void Given_OversizedPartialPacket_When_ConsumedAndNextPacketProcessed_Then_PacketSizeRemainsConstantAndOversizedBufferNotPooled()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        int originalPacketSize = stateObj.GetPacketSize();
        byte[] first = CreateTdsPacket(0x04, 0x00, 1, 16, 0x51);
        byte[] oversizedTail = new byte[originalPacketSize + 512];
        oversizedTail[0] = 0x04;
        oversizedTail[1] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(oversizedTail.AsSpan(2, 2), (ushort)oversizedTail.Length);
        s_partialPacketField.SetValue(stateObj, new Packet { Buffer = Concat(first, new byte[] { 0x04 }), CurrentLength = first.Length + 1, DataLength = 16 });
        stateObj.ProcessSniSlice(oversizedTail, 1, oversizedTail.Length - 1);
        byte[] oversizedBuffer = stateObj.PartialPacket.Buffer;
        byte[] normalPacket = CreateTdsPacket(0x04, 0x01, 2, 16, 0x52);

        // Act
        int packetSizeDuringOversized;
        int packetSizeAfterRecovery;
        int inBuffLenAfterRecovery;
        bool oversizedInPool;
        try
        {
            stateObj.ProcessSniSlice(Array.Empty<byte>(), 0, 0);
            packetSizeDuringOversized = stateObj.GetPacketSize();
            stateObj.ProcessSniSlice(normalPacket, 0, normalPacket.Length);
            packetSizeAfterRecovery = stateObj.GetPacketSize();
            inBuffLenAfterRecovery = stateObj.CurrentInBuffer.Length;
            oversizedInPool = SpareInBuffersContain(stateObj, oversizedBuffer);
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(IsPohPinnedBuffer(oversizedBuffer));
        Assert.AreEqual(originalPacketSize, packetSizeDuringOversized);
        Assert.AreEqual(originalPacketSize, packetSizeAfterRecovery);
        Assert.AreEqual(originalPacketSize, inBuffLenAfterRecovery);
        Assert.IsFalse(oversizedInPool);
    }

    /// <summary>驗證當既有 _partialPacket.Buffer 小於封包實際需求長度時，MultiplexPackets 會安全擴容為 POH 緩衝而不拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_UndersizedPartialPacketBuffer_When_RemainingPayloadArrives_Then_GrowsSafelyToPohBufferAndCompletesPacket()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] fullPacket = CreateTdsPacket(0x04, 0x01, 1, 40, 0x88);
        byte[] tinyBuffer = fullPacket.AsSpan(0, 12).ToArray();
        s_partialPacketField.SetValue(stateObj, new Packet { Buffer = tinyBuffer, CurrentLength = tinyBuffer.Length, DataLength = 40 });
        byte[] remaining = fullPacket.AsSpan(12).ToArray();

        // Act
        bool isPoh;
        byte[]? resultBytes;
        try
        {
            stateObj.ProcessSniSlice(remaining, 0, remaining.Length);
            isPoh = IsPohPinnedBuffer(stateObj.CurrentInBuffer);
            resultBytes = stateObj.CurrentInBuffer.AsSpan(0, stateObj._inBytesRead).ToArray();
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsTrue(isPoh);
        Assert.AreEqual(fullPacket.Length, stateObj._inBytesRead);
        CollectionAssert.AreEqual(fullPacket, resultBytes);
    }

    #endregion

    #region StateSnapshot 重播、MD5 與緩衝歸還防護

    /// <summary>驗證在 _snapshot 啟用狀態下執行多封包拆分與重播時，所有緩衝區皆受 ContainsBuffer 防護且不違反 DEBUG MD5 雜湊。</summary>
    [TestMethod]
    public void Given_ActiveSnapshot_When_ProcessSniSliceReceivesCoalescedPacketsAndReplays_Then_SnapshotProtectsBuffersAndMatchesData()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] p0 = CreateTdsPacket(0x04, 0x00, 1, 16, 0x91);
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 2, 16, 0x92);
        byte[] p2 = CreateTdsPacket(0x04, 0x01, 3, 16, 0x93);
        stateObj.ProcessSniSlice(p0, 0, p0.Length);
        byte[] snapshottedP0 = stateObj.CurrentInBuffer;
        stateObj.SetSnapshot();
        byte[] coalesced = Concat(p1, p2);

        // Act
        bool p0InPool;
        byte[]? replayedBytes;
        int replayedLen;
        try
        {
            stateObj.ProcessSniSlice(coalesced, 0, coalesced.Length);
            p0InPool = SpareInBuffersContain(stateObj, snapshottedP0);
            stateObj.PrepareReplaySnapshot();
            replayedLen = stateObj._inBytesRead;
            replayedBytes = stateObj.CurrentInBuffer.AsSpan(0, replayedLen).ToArray();
            stateObj.ResetSnapshot();
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsFalse(p0InPool);
        Assert.AreEqual(p0.Length, replayedLen);
        CollectionAssert.AreEqual(p0, replayedBytes);
    }

    /// <summary>驗證當 _snapshot 持有 _inBytesRead 為 0 的空緩衝時，ReturnSpareInBuffer 會拒絕將該緩衝回收到備用池。</summary>
    [TestMethod]
    public void Given_SnapshotContainingZeroByteBuffer_When_ReturnSpareInBufferCalled_Then_BufferIsNotPooled()
    {
        // Arrange
        LocalAppContextSwitches.s_useCompatibilityProcessSni = LocalAppContextSwitches.SwitchValue.True;
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] zeroReadBuffer = stateObj.CurrentInBuffer;
        stateObj.SetSnapshot();

        // Act
        bool containedInPool;
        try
        {
            stateObj.ReturnSpareInBuffer(zeroReadBuffer);
            containedInPool = SpareInBuffersContain(stateObj, zeroReadBuffer);
            stateObj.ResetSnapshot();
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsFalse(containedInPool);
        Assert.IsNull(s_snapshotField.GetValue(stateObj));
    }

    #endregion

    #region ProcessSniPacket 交接與相容模式正規化

    /// <summary>驗證透過 ProcessSniPacket 消費已完成之 _partialPacket 時，會正確交接緩衝區並將舊 _inBuff 歸還至備用池。</summary>
    [TestMethod]
    public void Given_CompletePartialPacket_When_ProcessSniPacketCalled_Then_ConsumesPartialAndRecyclesPreviousInBuffer()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        var stateObj = new ProbeMuxStateObject(parser);
        byte[] p1 = CreateTdsPacket(0x04, 0x01, 1, 16, 0xA1);
        byte[] p2 = CreateTdsPacket(0x04, 0x01, 2, 16, 0xA2);
        byte[] originalInBuff = stateObj.CurrentInBuffer;
        stateObj.ProcessSniSlice(p1, 0, p1.Length);
        byte[] partialInBuff = stateObj.CurrentInBuffer;
        // 透過 AppendSlice 建立完整 partialPacket 以便進入 ProcessSniPacket 的 partial 分支
        s_partialPacketField.SetValue(stateObj, null);
        s_appendSliceMethod.Invoke(stateObj, new object[] { p2, 0, p2.Length });
        byte[] beforeCallInBuff = stateObj.CurrentInBuffer;

        // Act
        int bytesRead;
        byte[]? consumedBytes;
        bool recycledOldInBuff;
        try
        {
            stateObj.ProcessSniPacket(default, error: 0);
            bytesRead = stateObj._inBytesRead;
            consumedBytes = stateObj.CurrentInBuffer.AsSpan(0, bytesRead).ToArray();
            recycledOldInBuff = SpareInBuffersContain(stateObj, beforeCallInBuff);
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.AreEqual(p2.Length, bytesRead);
        CollectionAssert.AreEqual(p2, consumedBytes);
        Assert.IsTrue(recycledOldInBuff);
        Assert.IsTrue(IsPohPinnedBuffer(originalInBuff));
        Assert.IsTrue(IsPohPinnedBuffer(partialInBuff));
    }

    /// <summary>驗證暖機後透過 ProcessSniPacket 處理合併與拆分封包在穩態下配置為 0 位元組。</summary>
    [TestMethod]
    public void Given_WarmedProbeStateObject_When_ProcessSniPacketHandlesCoalescedPackets_Then_AllocatesZeroBytes()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        var stateObj = new ProbeMuxStateObject(parser);
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 1, 24, 0xC1);
        byte[] p2 = CreateTdsPacket(0x04, 0x01, 2, 24, 0xC2);
        stateObj.SetNextPacketData(Concat(p1, p2));
        stateObj.ProcessSniPacket(default, error: 0);
        stateObj.ProcessSniPacket(default, error: 0);

        // Act
        long allocated;
        try
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 32; i++)
            {
                stateObj.ProcessSniPacket(default, error: 0);
                stateObj.ProcessSniPacket(default, error: 0);
            }
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(p2.Length, stateObj._inBytesRead);
    }

    /// <summary>驗證 SetPacketSize 遇剩餘未讀資料大於目標大小時，會在修改 _packetSize 與清空備用池前拋出例外。</summary>
    [TestMethod]
    public void Given_UnreadDataLargerThanTargetSize_When_SetPacketSizeCalled_Then_ThrowsWithoutCorruptingPacketSizeOrPool()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        int originalPacketSize = stateObj.GetPacketSize();
        byte[] extra = GC.AllocateUninitializedArray<byte>(originalPacketSize, pinned: true);
        stateObj.ReturnSpareInBuffer(extra);
        stateObj.SetBuffer(CreateTdsPacket(0x04, 0x01, 1, 600, 0xD2), 0, 608);
        int spareCountBefore = GetSpareInBufferCount(stateObj);

        // Act
        Action act = () => stateObj.SetPacketSize(512);

        // Assert
        try
        {
            Assert.ThrowsException<ArgumentOutOfRangeException>(act);
            Assert.AreEqual(originalPacketSize, stateObj.GetPacketSize());
            Assert.AreEqual(spareCountBefore, GetSpareInBufferCount(stateObj));
        }
        finally { stateObj.DisposeCounters(); }
    }

    /// <summary>驗證當 _inBuff 暫時超長但 _packetSize 未變時，呼叫 SetPacketSize 會正規化 _inBuff、保留備用池並回傳 false。</summary>
    [TestMethod]
    public void Given_OversizedInBuffWithUnchangedPacketSize_When_SetPacketSizeCalled_Then_ReturnsFalseAndPreservesSparePool()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        int originalPacketSize = stateObj.GetPacketSize();
        byte[] pooled = GC.AllocateUninitializedArray<byte>(originalPacketSize, pinned: true);
        stateObj.ReturnSpareInBuffer(pooled);
        stateObj.SetBuffer(GC.AllocateUninitializedArray<byte>(originalPacketSize + 512, pinned: true), 0, 0);

        // Act
        bool changed;
        int inBuffLen;
        try
        {
            changed = stateObj.SetPacketSize(originalPacketSize);
            inBuffLen = stateObj.CurrentInBuffer.Length;
        }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsFalse(changed);
        Assert.AreEqual(originalPacketSize, inBuffLen);
        Assert.AreSame(pooled, stateObj.CurrentInBuffer);
    }

    #endregion

    #region 生命週期清理、DEBUG 釋放守衛與例外安全

    /// <summary>驗證 DisposeCounters 會清除 _partialPacket、雙槽 Packet 池並將殘留的 _partialPacket.Buffer 清零。</summary>
    [TestMethod]
    public void Given_ActivePartialPacketAndPooledPackets_When_DisposeCountersCalled_Then_ClearsPoolsAndZerosBuffer()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 1, 16, 0xB1);
        byte[] p2 = CreateTdsPacket(0x04, 0x01, 2, 16, 0xB2);
        byte[] combined = Concat(p1, p2);
        stateObj.ProcessSniSlice(combined, 0, combined.Length);
        stateObj.ProcessSniSlice(Array.Empty<byte>(), 0, 0);
        // 再次拆分以同時持有 _partialPacket 與備用 Packet 槽
        stateObj.ProcessSniSlice(combined, 0, combined.Length);
        byte[] heldPartialBuffer = stateObj.PartialPacket.Buffer;

        // Act
        stateObj.DisposeCounters();

        // Assert
        Assert.IsNull(stateObj.PartialPacket);
        Assert.IsNull(s_sparePacket0Field.GetValue(stateObj));
        Assert.IsNull(s_sparePacket1Field.GetValue(stateObj));
        Assert.AreEqual(0, GetSpareInBufferCount(stateObj));
        Assert.IsTrue(heldPartialBuffer.AsSpan(0, p2.Length).IndexOfAnyExcept((byte)0) < 0);
    }

    /// <summary>驗證當 AppendSliceToPartialPacket 收到越界參數時，會在租借任何 Packet 或緩衝區前直接拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_OutOfRangeSliceArguments_When_AppendSliceToPartialPacketCalled_Then_ThrowsBeforeAllocatingOrSettingPartialPacket()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] smallSource = new byte[4];

        // Act
        Action act = () =>
        {
            try { s_appendSliceMethod.Invoke(stateObj, new object[] { smallSource, 2, 10 }); }
            catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
        };

        // Assert
        try { Assert.ThrowsException<ArgumentOutOfRangeException>(act); Assert.IsNull(stateObj.PartialPacket); }
        finally { stateObj.DisposeCounters(); }
    }

    /// <summary>驗證當 _partialPacket 已有實例時呼叫 SetPartialPacket 會拋出 InvalidOperationException 並安全卸載傳入封包之緩衝。</summary>
    [TestMethod]
    public void Given_ExistingPartialPacket_When_SetPartialPacketReceivesSecondPacket_Then_ThrowsAndDetachesSecondPacket()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        int packetSize = stateObj.GetPacketSize();
        var existing = new Packet { Buffer = new byte[packetSize], CurrentLength = 4 };
        byte[] secondBuf = GC.AllocateUninitializedArray<byte>(packetSize, pinned: true);
        var second = new Packet { Buffer = secondBuf, CurrentLength = 4 };
        s_partialPacketField.SetValue(stateObj, existing);

        // Act
        Action act = () =>
        {
            try { s_setPartialPacketMethod.Invoke(stateObj, new object[] { second }); }
            catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
        };

        // Assert
        try
        {
            Assert.ThrowsException<InvalidOperationException>(act);
            Assert.AreSame(existing, stateObj.PartialPacket);
            Assert.IsTrue(SpareInBuffersContain(stateObj, secondBuf));
        }
        finally { stateObj.DisposeCounters(); }
    }

    /// <summary>驗證 Packet.DetachBufferAndDispose 會回傳並解除原始緩衝參照，且於再次呼叫 ResetForReuse 後可安全重用。</summary>
    [TestMethod]
    public void Given_DetachedPacket_When_ResetForReuseCalled_Then_RestoresStateAndAllowsAccess()
    {
        // Arrange
        byte[] initial = new byte[16];
        byte[] next = new byte[32];
        var packet = new Packet();
        packet.ResetForReuse(initial, currentLength: 10, dataLength: 2);
        byte[] detached = packet.DetachBufferAndDispose();

        // Act
        packet.ResetForReuse(next, currentLength: 20, dataLength: 12);

        // Assert
        Assert.AreSame(initial, detached);
        Assert.AreSame(next, packet.Buffer);
        Assert.AreEqual(20, packet.CurrentLength);
        Assert.AreEqual(12, packet.DataLength);
    }

    /// <summary>驗證當 _inBuff 位於 _snapshot 中時，NormalizeInBufferToPacketSize 會配置新緩衝以避免直接 I/O 覆寫重播資料。</summary>
    [TestMethod]
    public void Given_InBuffContainedInSnapshot_When_NormalizeInBufferToPacketSizeCalled_Then_ReplacesWithFreshBuffer()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] p0 = CreateTdsPacket(0x04, 0x01, 1, 16, 0xE1);
        stateObj.ProcessSniSlice(p0, 0, p0.Length);
        byte[] snapshotted = stateObj.CurrentInBuffer;
        stateObj.SetSnapshot();

        // Act
        bool replaced, inPool;
        try { s_normalizeInBuffMethod.Invoke(stateObj, null); replaced = !ReferenceEquals(snapshotted, stateObj.CurrentInBuffer); inPool = SpareInBuffersContain(stateObj, snapshotted); stateObj.ResetSnapshot(); }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsTrue(replaced); Assert.IsFalse(inPool);
    }

    /// <summary>驗證當 DisposeCounters 已執行後呼叫 SetPartialPacket，不會使 _partialPacket 復活且會清零卸載的緩衝區。</summary>
    [TestMethod]
    public void Given_DisposedStateObject_When_SetPartialPacketCalled_Then_DoesNotResurrectAndClearsBuffer()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] buf = GC.AllocateUninitializedArray<byte>(stateObj.GetPacketSize(), pinned: true);
        buf.AsSpan().Fill(0x5A);
        var latePacket = new Packet { Buffer = buf, CurrentLength = 16 };
        stateObj.DisposeCounters();

        // Act
        s_setPartialPacketMethod.Invoke(stateObj, new object[] { latePacket });

        // Assert
        Assert.IsNull(stateObj.PartialPacket);
        Assert.IsTrue(buf.AsSpan().IndexOfAnyExcept((byte)0) < 0);
    }

    /// <summary>驗證 MultiplexPackets CreatedBy(5) 在非零 dataOffset 下執行 DEBUG 0xFF 填充時不會覆寫有效酬載位元組。</summary>
    [TestMethod]
    public void Given_NonZeroDataOffset_When_MultiplexPacketsCreatedBy5Runs_Then_PreservesActivePayloadBytes()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] prefix = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };
        byte[] p1 = CreateTdsPacket(0x04, 0x00, 1, 12, 0x77), p2 = CreateTdsPacket(0x04, 0x01, 2, 12, 0x88);
        byte[] dataBuffer = Concat(prefix, p1, p2);
        object?[] args = new object?[] { dataBuffer, prefix.Length, p1.Length + p2.Length, null, 0, 0, null, false, false, false, false };

        // Act
        try { s_multiplexPacketsMethod.Invoke(stateObj, args); }
        finally { ((Packet?)args[6])?.DetachBufferAndDispose(); stateObj.DisposeCounters(); }

        // Assert
        Assert.IsTrue((bool)args[7]!);
        Assert.AreEqual(p1.Length, (int)args[5]!);
        CollectionAssert.AreEqual(p1, dataBuffer.AsSpan(prefix.Length, p1.Length).ToArray());
    }

    /// <summary>驗證 ReturnSpareInBuffer 遇超大未別名 POH 緩衝時，會將其清零且不放回備用緩衝池。</summary>
    [TestMethod]
    public void Given_OversizedUnaliasedBuffer_When_ReturnSpareInBufferCalled_Then_ClearsAndDropsBuffer()
    {
        // Arrange
        var stateObj = new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;
        byte[] oversized = GC.AllocateUninitializedArray<byte>(stateObj.GetPacketSize() + 128, pinned: true);
        oversized.AsSpan().Fill(0x3C);

        // Act
        bool inPool;
        try { stateObj.ReturnSpareInBuffer(oversized); inPool = SpareInBuffersContain(stateObj, oversized); }
        finally { stateObj.DisposeCounters(); }

        // Assert
        Assert.IsFalse(inPool);
        Assert.IsTrue(oversized.AsSpan().IndexOfAnyExcept((byte)0) < 0);
    }

    /// <summary>驗證當外部明確設定較小未讀 _inBuff（如測試 Probe）且切片超過其長度時，ProcessSniSlice 仍會拋出 ArgumentOutOfRangeException 而不覆寫為 _packetSize。</summary>
    [TestMethod]
    public void Given_ExplicitSmallUnusedInBuff_When_ProcessSniSliceExceedsInBuffLength_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] smallBuf = new byte[4];
        stateObj.SetBuffer(smallBuf, 0, 0);
        byte[] slice = new byte[16];

        // Act
        Action act = () => stateObj.ProcessSniSlice(slice, 0, slice.Length);

        // Assert
        try { Assert.ThrowsException<ArgumentOutOfRangeException>(act); Assert.AreSame(smallBuf, stateObj.CurrentInBuffer); }
        finally { stateObj.DisposeCounters(); }
    }

#if DEBUG
    /// <summary>驗證在 DEBUG 組態下對已執行 DetachBufferAndDispose 的 Packet 存取屬性時會觸發 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_DetachedPacketInDebug_When_CurrentLengthAccessed_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var packet = new Packet();
        packet.ResetForReuse(new byte[16], currentLength: 10, dataLength: 2);
        packet.DetachBufferAndDispose();

        // Act
        Action act = () => _ = packet.CurrentLength;

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }
#endif

    #endregion
}
