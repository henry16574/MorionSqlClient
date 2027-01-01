extern alias OfficialClient;

using System;
using System.Threading;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using Microsoft.Data.SqlTypes;

namespace Morion.SqlClient.Benchmarks;

/// <summary>
/// 同進程對照純量基準、官方 Microsoft.Data.SqlClient 7.1.2 (OfficialClient alias，需先將 Half 拓寬為 float 方可封裝 SqlVector&lt;float&gt;)
/// 與 Morion.SqlClient 5 層 SIMD (Vector512 → Vector256 → Vector128 → Scalar) Half-to-Single 拓寬算子。
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
public class SqlVectorSimdAbBenchmarks
{
    private Half[] _halfSource = null!;
    private float[] _floatDestination = null!;
    private float _sink;

    [Params(16, 256, 1536)]
    public int Dimensions { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var rng = new Random(42);
        _halfSource = new Half[Dimensions];
        _floatDestination = new float[Dimensions];

        for (int i = 0; i < Dimensions; i++)
        {
            _halfSource[i] = (Half)(rng.NextDouble() * 2.0 - 1.0);
        }

        // Pre-verify bit-exact output equivalence before timing
        var scalarExpected = new float[Dimensions];
        SqlVector<float>.WidenHalfScalar(_halfSource, scalarExpected);
        SqlVector<float>.WidenHalfSpanToSingle(_halfSource, _floatDestination);
        for (int i = 0; i < Dimensions; i++)
        {
            if (BitConverter.SingleToInt32Bits(scalarExpected[i]) != BitConverter.SingleToInt32Bits(_floatDestination[i]))
            {
                throw new InvalidOperationException($"SIMD equivalence mismatch at lane {i}.");
            }
        }
    }

    [Benchmark(Baseline = true)]
    public float Official_PreallocatedBuffer_ScalarWidenToSqlVectorFloat()
    {
        ReadOnlySpan<Half> src = _halfSource;
        Span<float> dst = _floatDestination;
        if (dst.Length < src.Length)
        {
            throw new InvalidOperationException("Destination span too short.");
        }

        for (int i = 0; i < src.Length; i++)
        {
            dst[i] = (float)src[i];
        }

        var officialVec = new OfficialClient::Microsoft.Data.SqlTypes.SqlVector<float>(_floatDestination);
        float tail = officialVec.Memory.Span[^1];
        Volatile.Write(ref _sink, tail);
        return tail;
    }

    [Benchmark]
    public float Morion_Simd5Tier_WidenToSqlVectorFloat()
    {
        SqlVector<float>.WidenHalfSpanToSingle(_halfSource, _floatDestination);
        var morionVec = new SqlVector<float>(_floatDestination);
        float tail = morionVec.Memory.Span[^1];
        Volatile.Write(ref _sink, tail);
        return tail;
    }

    [Benchmark]
    public float Scalar_Kernel_WidenHalfScalar()
    {
        SqlVector<float>.WidenHalfScalar(_halfSource, _floatDestination);
        float tail = _floatDestination[^1];
        Volatile.Write(ref _sink, tail);
        return tail;
    }

    [Benchmark]
    public float Morion_Simd5Tier_WidenHalfSpanToSingle()
    {
        SqlVector<float>.WidenHalfSpanToSingle(_halfSource, _floatDestination);
        float tail = _floatDestination[^1];
        Volatile.Write(ref _sink, tail);
        return tail;
    }
}
