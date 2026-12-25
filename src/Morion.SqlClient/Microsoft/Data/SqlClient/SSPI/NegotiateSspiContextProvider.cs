// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Buffers;
using System.Diagnostics;
using System.Net.Security;
using Microsoft.Data.SqlClient.Internal;

#nullable enable

namespace Microsoft.Data.SqlClient
{
    internal sealed class NegotiateSspiContextProvider : SspiContextProvider, IDisposable
    {
        private NegotiateAuthentication? _negotiateAuth;

        private protected override void Initialize() => Dispose();

        protected override bool GenerateContext(ReadOnlySpan<byte> incomingBlob, IBufferWriter<byte> outgoingBlobWriter, SspiAuthenticationParameters authParams)
        {
            var negotiateAuth = GetNegotiateAuthenticationForParams(authParams, forceNew: incomingBlob.IsEmpty);
            byte[]? sendBuff;
            NegotiateAuthenticationStatusCode statusCode;
            try
            {
                sendBuff = negotiateAuth.GetOutgoingBlob(incomingBlob, out statusCode);
            }
            catch
            {
                Dispose();
                throw;
            }

            // Log session id, status code and the actual SPN used in the negotiation
            SqlClientEventSource.Log.TryTraceEvent("{0}.{1} | Info | Session Id {2}, StatusCode={3}, SPN={4}", nameof(NegotiateSspiContextProvider),
                nameof(GenerateContext), _physicalStateObj.SessionId, statusCode, negotiateAuth.TargetName);

            if (statusCode is NegotiateAuthenticationStatusCode.Completed or NegotiateAuthenticationStatusCode.ContinueNeeded)
            {
                if (sendBuff is not null)
                {
                    outgoingBlobWriter.Write(sendBuff);
                }
                return true;
            }

            Dispose();
            return false;
        }

        public void Dispose()
        {
            _negotiateAuth?.Dispose();
            _negotiateAuth = null;
        }

        private NegotiateAuthentication GetNegotiateAuthenticationForParams(SspiAuthenticationParameters authParams, bool forceNew)
        {
            if (_negotiateAuth is { })
            {
                if (!forceNew && string.Equals(_negotiateAuth.TargetName, authParams.Resource, StringComparison.Ordinal))
                {
                    return _negotiateAuth;
                }

                // Dispose of it since we're not going to use it now
                _negotiateAuth.Dispose();
                _negotiateAuth = null;
            }

            return _negotiateAuth = new(new NegotiateAuthenticationClientOptions { Package = "Negotiate", TargetName = authParams.Resource });
        }
    }
}
#endif
