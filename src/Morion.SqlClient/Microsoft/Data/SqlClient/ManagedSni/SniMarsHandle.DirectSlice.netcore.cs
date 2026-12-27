// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    internal sealed partial class SniMarsHandle
    {
        /// <summary>
        /// Delivers a contiguous <c>SMUX_DATA</c> payload directly from the lower transport packet
        /// without renting, copying into, and returning an intermediate <see cref="SniPacket"/>.
        /// Falls back to queuing a pooled packet only when no async receive is currently pending.
        /// </summary>
        public void HandleReceiveDirectSlice(byte[] sliceBuffer, int sliceOffset, int sliceLength, uint highwater)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                SniPacket firstDone = null;
                uint firstStatus = TdsEnums.SNI_SUCCESS;
                List<(SniPacket Packet, uint Status)> extraDone = null;
                bool deliveredAsync = false;

                lock (_sessionLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return;
                    }

                    if (unchecked((int)(highwater - _sendHighwater)) > 0)
                    {
                        _sendHighwater = highwater;
                        SendPendingPacketsLocked(ref firstDone, ref firstStatus, ref extraDone);
                    }

                    lock (_receiveQueueLock)
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                        {
                            // Session disposed before enqueue; drop slice so queued packets cannot leak.
                        }
                        else if (_asyncReceives == 0)
                        {
                            SniPacket queued = RentPacket(headerSize: 0, dataSize: sliceLength);
                            queued.AppendSlice(sliceBuffer, sliceOffset, sliceLength);
                            _receivedPacketQueue.Enqueue(queued);
                            _packetEvent?.Set();
                        }
                        else
                        {
                            _asyncReceives--;
                            _receiveHighwater++;
                            deliveredAsync = true;
                        }
                    }
                }

                try
                {
                    CompleteSyncDrainedPackets(firstDone, firstStatus, extraDone);
                }
                finally
                {
                    if (deliveredAsync)
                    {
                        try
                        {
                            Debug.Assert(_callbackObject != null);
                            ((TdsParserStateObject)_callbackObject).ReadAsyncSliceCallback(sliceBuffer, sliceOffset, sliceLength);
                        }
                        finally
                        {
                            SendAckIfNecessary();
                        }
                    }
                }
            }
        }
    }
}

#endif
