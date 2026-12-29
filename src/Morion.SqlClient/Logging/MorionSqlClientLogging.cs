using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Configures zero-reflection <see cref="ILoggerFactory"/> diagnostics for Morion.SqlClient
    /// (compatible with Serilog 4.3+ via <c>Serilog.Extensions.Logging</c> under NativeAOT).
    /// </summary>
    public static class MorionSqlClientLogging
    {
        private static ILoggerFactory s_loggerFactory = NullLoggerFactory.Instance;
        private static ILogger s_logger = NullLogger.Instance;

        /// <summary>
        /// Gets or sets the <see cref="ILoggerFactory"/> used by Morion.SqlClient diagnostics.
        /// Setting a factory automatically creates a category logger for <c>Microsoft.Data.SqlClient</c>.
        /// </summary>
        public static ILoggerFactory LoggerFactory
        {
            get => Volatile.Read(ref s_loggerFactory);
            set
            {
                ILoggerFactory effective = value ?? NullLoggerFactory.Instance;
                ILogger logger = ReferenceEquals(effective, NullLoggerFactory.Instance)
                    ? NullLogger.Instance
                    : effective.CreateLogger("Microsoft.Data.SqlClient");
                Volatile.Write(ref s_loggerFactory, effective);
                Volatile.Write(ref s_logger, logger);
            }
        }

        internal static bool HasLogger
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !ReferenceEquals(Volatile.Read(ref s_logger), NullLogger.Instance);
        }

        internal static ILogger Logger
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Volatile.Read(ref s_logger);
        }
    }
}
