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
public sealed partial class MultiplexerBufferPoolingTests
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

}
