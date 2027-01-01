extern alias OfficialClient;

using System;
using System.Threading;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Utilities;

namespace Morion.SqlClient.Benchmarks;

/// <summary>
/// 同進程對照官方 Microsoft.Data.SqlClient 與 Morion.SqlClient SourceGen 連線字串剖析效能，
/// 以及 &gt;= 85,000 B LOH 直配 vs HybridLargeIoBufferPool / SniPacket 非釘選 2 的冪次有界池穩態 0 B 配置效能。
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
public class ConnectionStringAndHybridPoolBenchmarks
{
    private const string SampleConnectionString =
        "Server=np:\\\\.\\pipe\\sql\\query;Database=BenchDb;Trusted_Connection=yes;TrustServerCertificate=true;" +
        "MultipleActiveResultSets=true;Connection Timeout=15;Max Pool Size=64;Application Name=MorionSqlBench;";

    private SniPacket _pooledLargePacket = null!;
    private int _sink;

    [GlobalSetup]
    public void Setup()
    {
        HybridLargeIoBufferPool.Trim();
        byte[] warmup = HybridLargeIoBufferPool.RentLarge(100_000);
        HybridLargeIoBufferPool.ReturnLarge(warmup, clearLength: 0);

        _pooledLargePacket = new SniPacket(owner: null, id: 1);
        _pooledLargePacket.Allocate(headerLength: 8, dataLength: 100_000, preferPinned: true);
        _pooledLargePacket.Release();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        HybridLargeIoBufferPool.Trim();
    }

    [Benchmark(Baseline = true)]
    public int Official_ConnectionStringBuilder_Parse()
    {
        var builder = new OfficialClient::Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SampleConnectionString);
        int checksum = builder.ConnectTimeout + builder.MaxPoolSize + (builder.MultipleActiveResultSets ? 1 : 0);
        Volatile.Write(ref _sink, checksum);
        return checksum;
    }

    [Benchmark]
    public int Morion_ConnectionStringBuilder_Parse()
    {
        var builder = new SqlConnectionStringBuilder(SampleConnectionString);
        int checksum = builder.ConnectTimeout + builder.MaxPoolSize + (builder.MultipleActiveResultSets ? 1 : 0);
        Volatile.Write(ref _sink, checksum);
        return checksum;
    }

    [Benchmark]
    public int Morion_HybridLargeIoBufferPool_RentReturn_128KB()
    {
        byte[] buffer = HybridLargeIoBufferPool.RentLarge(100_000);
        if (buffer.Length < 131_072)
        {
            throw new InvalidOperationException("Expected 128 KB power-of-2 bucket.");
        }

        buffer[0] = 0x5A;
        int len = buffer.Length;
        HybridLargeIoBufferPool.ReturnLarge(buffer, clearLength: 16);
        Volatile.Write(ref _sink, len);
        return len;
    }

    [Benchmark]
    public int Morion_SniPacket_LargePayload_AllocateRelease_128KB()
    {
        _pooledLargePacket.Allocate(headerLength: 8, dataLength: 100_000, preferPinned: true);
        if (_pooledLargePacket.IsPinnedBuffer)
        {
            throw new InvalidOperationException(">= 85,000 B packet buffer must not be pinned on POH.");
        }

        _pooledLargePacket.SetLengthFromDirectRead(64);
        int cap = _pooledLargePacket.RawBuffer.Length;
        _pooledLargePacket.Release();
        Volatile.Write(ref _sink, cap);
        return cap;
    }
}
