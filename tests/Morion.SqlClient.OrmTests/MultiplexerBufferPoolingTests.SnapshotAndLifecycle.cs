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

public sealed partial class MultiplexerBufferPoolingTests
{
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
