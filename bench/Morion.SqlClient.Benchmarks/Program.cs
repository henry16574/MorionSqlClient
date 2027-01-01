using System;
using BenchmarkDotNet.Running;

namespace Morion.SqlClient.Benchmarks;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 1 && string.Equals(args[0], "--self-verify", StringComparison.Ordinal))
        {
            RunSelfVerifyGate();
            Console.WriteLine("BENCHMARK_SELF_VERIFY_OK");
            return 0;
        }

        _ = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
        return 0;
    }

    private static void RunSelfVerifyGate()
    {
        var vecBench = new SqlVectorSimdAbBenchmarks { Dimensions = 1536 };
        vecBench.Setup();
        _ = vecBench.Official_PreallocatedBuffer_ScalarWidenToSqlVectorFloat();
        _ = vecBench.Morion_Simd5Tier_WidenToSqlVectorFloat();
        _ = vecBench.Scalar_Kernel_WidenHalfScalar();
        _ = vecBench.Morion_Simd5Tier_WidenHalfSpanToSingle(); // JIT warm-up

        long beforeVec = GC.GetAllocatedBytesForCurrentThread();
        float simdTail = vecBench.Morion_Simd5Tier_WidenHalfSpanToSingle();
        float wrappedTail = vecBench.Morion_Simd5Tier_WidenToSqlVectorFloat();
        long vecAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeVec;
        float scalarTail = vecBench.Scalar_Kernel_WidenHalfScalar();

        if (BitConverter.SingleToInt32Bits(simdTail) != BitConverter.SingleToInt32Bits(scalarTail) ||
            BitConverter.SingleToInt32Bits(wrappedTail) != BitConverter.SingleToInt32Bits(scalarTail))
        {
            throw new InvalidOperationException("SIMD vs Scalar tail equivalence check failed.");
        }

        if (vecAlloc != 0L)
        {
            throw new InvalidOperationException($"Expected 0 B allocation for Morion_Simd5Tier_WidenHalfSpanToSingle, got {vecAlloc} B.");
        }

        var poolBench = new ConnectionStringAndHybridPoolBenchmarks();
        poolBench.Setup();
        try
        {
            int officialCs = poolBench.Official_ConnectionStringBuilder_Parse();
            int morionCs = poolBench.Morion_ConnectionStringBuilder_Parse();
            if (officialCs != morionCs)
            {
                throw new InvalidOperationException($"ConnectionStringBuilder checksum mismatch ({officialCs} vs {morionCs}).");
            }

            _ = poolBench.Morion_HybridLargeIoBufferPool_RentReturn_128KB();
            _ = poolBench.Morion_SniPacket_LargePayload_AllocateRelease_128KB();

            long beforePool = GC.GetAllocatedBytesForCurrentThread();
            _ = poolBench.Morion_HybridLargeIoBufferPool_RentReturn_128KB();
            _ = poolBench.Morion_SniPacket_LargePayload_AllocateRelease_128KB();
            long poolAlloc = GC.GetAllocatedBytesForCurrentThread() - beforePool;
            if (poolAlloc != 0L)
            {
                throw new InvalidOperationException($"Expected 0 B steady-state allocation for HybridLargeIoBufferPool + SniPacket, got {poolAlloc} B.");
            }
        }
        finally
        {
            poolBench.Cleanup();
        }

        var rowBench = new TypedRowSourceAndPacketBenchmarks { RowCount = 256 };
        rowBench.Setup();
        long dtSum = rowBench.DataTableReader_ScanTypedColumns();
        long sgSum = rowBench.Morion_SourceGenSqlRowSource_ScanTypedColumns();
        if (dtSum != sgSum)
        {
            throw new InvalidOperationException($"SqlRowSource vs DataTableReader sum mismatch ({sgSum} vs {dtSum}).");
        }
    }
}
