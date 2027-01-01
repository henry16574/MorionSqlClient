// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Interop.Common.Sni;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Utilities;
using Microsoft.SqlServer.Server;


namespace Microsoft.Data.SqlClient.Parser
{
    internal sealed partial class TdsParser
    {

        private void SendPreLoginHandshake(
            byte[] instanceName,
            SqlConnectionEncryptOption encrypt,
            bool integratedSecurity,
            string serverCertificateFilename)
        {
            if (encrypt == SqlConnectionEncryptOption.Strict)
            {
                //Always validate the certificate when in strict encryption mode
                uint info = TdsEnums.SNI_SSL_VALIDATE_CERTIFICATE | TdsEnums.SNI_SSL_USE_SCHANNEL_CACHE | TdsEnums.SNI_SSL_SEND_ALPN_EXTENSION;

                // Strict is a connection invariant: record it before the TLS-first handshake.
                if (_connHandler?.EncryptionInfoAccumulator is { } strictAccumulator)
                {
                    strictAccumulator.Mode = SqlConnectionEncryptionMode.Strict;
                }
                EnableSsl(info, encrypt, integratedSecurity, serverCertificateFilename);

                // Since encryption has already been negotiated, we need to set encryption not supported in
                // prelogin so that we don't try to negotiate encryption again during ConsumePreLoginHandshake.
                _encryptionOption = EncryptionOptions.NOT_SUP;
            }

            // PreLoginHandshake buffer consists of:
            // 1) Standard header, with type = MT_PRELOGIN
            // 2) Consecutive 5 bytes for each option, (1 byte length, 2 byte offset, 2 byte payload length)
            // 3) Consecutive data blocks for each option

            // NOTE: packet data needs to be big endian - not the standard little endian used by
            // the rest of the parser.

            _physicalStateObj._outputMessageType = TdsEnums.MT_PRELOGIN;

            // Initialize option offset into payload buffer
            // 5 bytes for each option (1 byte length, 2 byte offset, 2 byte payload length)
            int offset = (int)PreLoginOptions.NUMOPT * 5 + 1;

            byte[] payload = new byte[(int)PreLoginOptions.NUMOPT * 5 + TdsEnums.MAX_PRELOGIN_PAYLOAD_LENGTH];
            int payloadLength = 0;

            // UNDONE - need to do some length verification to ensure packet does not
            // get too big!!!  Not beyond it's max length!

            for (int option = (int)PreLoginOptions.VERSION; option < (int)PreLoginOptions.NUMOPT; option++)
            {
                int optionDataSize = 0;

                // Fill in the option
                _physicalStateObj.WriteByte((byte)option);

                // Fill in the offset of the option data
                _physicalStateObj.WriteByte((byte)((offset & 0xff00) >> 8)); // send upper order byte
                _physicalStateObj.WriteByte((byte)(offset & 0x00ff)); // send lower order byte

                switch (option)
                {
                    case (int)PreLoginOptions.VERSION:
                        Version systemDataVersion = ADP.GetAssemblyVersion();

                        // Major and minor
                        payload[payloadLength++] = (byte)(systemDataVersion.Major & 0xff);
                        payload[payloadLength++] = (byte)(systemDataVersion.Minor & 0xff);

                        // Build (Big Endian)
                        payload[payloadLength++] = (byte)((systemDataVersion.Build & 0xff00) >> 8);
                        payload[payloadLength++] = (byte)(systemDataVersion.Build & 0xff);

                        // Sub-build (Little Endian)
                        payload[payloadLength++] = (byte)(systemDataVersion.Revision & 0xff);
                        payload[payloadLength++] = (byte)((systemDataVersion.Revision & 0xff00) >> 8);
                        offset += 6;
                        optionDataSize = 6;
                        break;

                    case (int)PreLoginOptions.ENCRYPT:
                        if (_encryptionOption == EncryptionOptions.NOT_SUP)
                        {
                            //If OS doesn't support encryption and encryption is not required, inform server "not supported" by client.
                            payload[payloadLength] = (byte)EncryptionOptions.NOT_SUP;
                        }
                        else
                        {
                            // Else, inform server of user request.
                            if (encrypt == SqlConnectionEncryptOption.Mandatory)
                            {
                                payload[payloadLength] = (byte)EncryptionOptions.ON;
                                _encryptionOption = EncryptionOptions.ON;
                            }
                            else
                            {
                                payload[payloadLength] = (byte)EncryptionOptions.OFF;
                                _encryptionOption = EncryptionOptions.OFF;
                            }
                        }

                        payloadLength += 1;
                        offset += 1;
                        optionDataSize = 1;
                        break;

                    case (int)PreLoginOptions.INSTANCE:
                        int i = 0;

                        while (instanceName[i] != 0)
                        {
                            payload[payloadLength] = instanceName[i];
                            payloadLength++;
                            i++;
                        }

                        payload[payloadLength] = 0; // null terminate
                        payloadLength++;
                        i++;

                        offset += i;
                        optionDataSize = i;
                        break;

                    case (int)PreLoginOptions.THREADID:
                        int threadID = TdsParserStaticMethods.GetCurrentThreadIdForTdsLoginOnly();

                        payload[payloadLength++] = (byte)((0xff000000 & threadID) >> 24);
                        payload[payloadLength++] = (byte)((0x00ff0000 & threadID) >> 16);
                        payload[payloadLength++] = (byte)((0x0000ff00 & threadID) >> 8);
                        payload[payloadLength++] = (byte)(0x000000ff & threadID);
                        offset += 4;
                        optionDataSize = 4;
                        break;

                    case (int)PreLoginOptions.MARS:
                        payload[payloadLength++] = (byte)(_fMARS ? 1 : 0);
                        offset += 1;
                        optionDataSize += 1;
                        break;

                    case (int)PreLoginOptions.TRACEID:
                        SerializeGuid(_connHandler._clientConnectionId, payload.AsSpan(payloadLength, GUID_SIZE));
                        payloadLength += GUID_SIZE;
                        offset += GUID_SIZE;
                        optionDataSize = GUID_SIZE;

                        ActivityCorrelator.ActivityId actId = ActivityCorrelator.Next();
                        SerializeGuid(actId.Id, payload.AsSpan(payloadLength, GUID_SIZE));
                        payloadLength += GUID_SIZE;
                        payload[payloadLength++] = (byte)(0x000000ff & actId.Sequence);
                        payload[payloadLength++] = (byte)((0x0000ff00 & actId.Sequence) >> 8);
                        payload[payloadLength++] = (byte)((0x00ff0000 & actId.Sequence) >> 16);
                        payload[payloadLength++] = (byte)((0xff000000 & actId.Sequence) >> 24);
                        int actIdSize = GUID_SIZE + sizeof(uint);
                        offset += actIdSize;
                        optionDataSize += actIdSize;

                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.SendPreLoginHandshake|INFO> ClientConnectionID {0}, ActivityID {1}", _connHandler?._clientConnectionId, actId);
                        break;

                    case (int)PreLoginOptions.FEDAUTHREQUIRED:
                        payload[payloadLength++] = 0x01;
                        offset += 1;
                        optionDataSize += 1;
                        break;

                    default:
                        Debug.Fail("UNKNOWN option in SendPreLoginHandshake");
                        break;
                }

                // Write data length
                _physicalStateObj.WriteByte((byte)((optionDataSize & 0xff00) >> 8));
                _physicalStateObj.WriteByte((byte)(optionDataSize & 0x00ff));
            }

            // Write out last option - to let server know the second part of packet completed
            _physicalStateObj.WriteByte((byte)PreLoginOptions.LASTOPT);

            // Write out payload
            _physicalStateObj.WriteByteArray(payload, payloadLength, 0);

            // Flush packet
            _physicalStateObj.WritePacket(TdsEnums.HARDFLUSH);
        }

        private void EnableSsl(uint info, SqlConnectionEncryptOption encrypt, bool integratedSecurity, string serverCertificateFilename)
        {
            uint error = 0;

            if (encrypt && !integratedSecurity)
            {
                // optimization: in case of SQL Authentication and encryption in TDS, set SNI_SSL_IGNORE_CHANNEL_BINDINGS
                // to let SNI know that it does not need to allocate/retrieve the Channel Bindings from the SSL context.
                // This applies to Native SNI
                info |= TdsEnums.SNI_SSL_IGNORE_CHANNEL_BINDINGS;
            }

            EncryptionInfoAccumulator accumulator = _connHandler?.EncryptionInfoAccumulator;

            // Managed SNI records the handshake into the accumulator from its certificate
            // validation callback, before EnableSsl returns, so a failed handshake's login
            // exception still carries what was observed.
            error = _physicalStateObj.EnableSsl(ref info, encrypt == SqlConnectionEncryptOption.Strict, serverCertificateFilename, accumulator);

            if (error != TdsEnums.SNI_SUCCESS)
            {
                _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));
                ThrowExceptionAndWarning(_physicalStateObj);
            }

            SslProtocols protocol = 0;

            // in the case where an async connection is made, encryption is used and Windows Authentication is used,
            // wait for SSL handshake to complete, so that the SSL context is fully negotiated before we try to use its
            // Channel Bindings as part of the Windows Authentication context build (SSL handshake must complete
            // before calling SNISecGenClientContext).
#if NET
            if (OsConstants.IsWindows)
#endif
            {
                error = _physicalStateObj.WaitForSSLHandShakeToComplete(out protocol);
                if (error != TdsEnums.SNI_SUCCESS)
                {
                    _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));
                    ThrowExceptionAndWarning(_physicalStateObj);
                }
            }

            string warningMessage = protocol.GetProtocolWarning();
            if (!string.IsNullOrEmpty(warningMessage))
            {
                if (!encrypt && LocalAppContextSwitches.SuppressInsecureTlsWarning)
                {
                    // Skip console warning
                    SqlClientEventSource.Log.TryTraceEvent("<sc|{0}|{1}|{2}>{3}", nameof(TdsParser), nameof(EnableSsl), SqlClientLogger.LogLevel.Warning, warningMessage);
                }
                else
                {
                    // This logs console warning of insecure protocol in use.
                    _logger.LogWarning(nameof(TdsParser), nameof(EnableSsl), warningMessage);
                }
            }

            // Transports that did not record the protocol during the handshake report it here.
            if (accumulator?.Protocol is null)
            {
                RecordNegotiatedProtocol(protocol);
            }

            // create a new packet encryption changes the internal packet size Bug# 228403
            _physicalStateObj.ClearAllWritePackets();
        }

        /// <summary>
        /// The size of a PRELOGIN option header that follows the option token: a 2-byte data
        /// offset and a 2-byte data length.
        /// </summary>
        private const int PreLoginOptionHeaderSize = 4;

        /// <summary>
        /// Returns the exact data length the server must declare for a PRELOGIN option whose
        /// value the client reads, or <see langword="null"/> for options whose value the client
        /// does not read (including unknown options), which may declare any length.
        /// </summary>
        private static int? GetExpectedPreLoginOptionLength(int option) => option switch
        {
            // UL_VERSION (4 bytes) followed by US_SUBBUILD (2 bytes).
            (int)PreLoginOptions.VERSION => 6,
            (int)PreLoginOptions.ENCRYPT => 1,
            (int)PreLoginOptions.INSTANCE => 1,
            (int)PreLoginOptions.MARS => 1,
            (int)PreLoginOptions.FEDAUTHREQUIRED => 1,
            _ => null,
        };

        /// <summary>
        /// Reads and validates the PRELOGIN option header that starts at
        /// <paramref name="headerOffset"/>: a big-endian 2-byte data offset followed by a
        /// big-endian 2-byte data length. The header must lie within
        /// <paramref name="preLoginResponse"/>, the declared length must equal
        /// <paramref name="expectedBytes"/> when one is given, and the option data the header
        /// describes must lie within <paramref name="preLoginResponse"/>.
        /// </summary>
        /// <param name="preLoginResponse">The PRELOGIN response.</param>
        /// <param name="headerOffset">The offset of the option header.</param>
        /// <param name="expectedBytes">
        /// The exact data length the option must declare, or <see langword="null"/> to accept
        /// any declared length for options whose data the client does not read.
        /// </param>
        /// <returns>
        /// The offset and length of the option data within
        /// <paramref name="preLoginResponse"/>.
        /// </returns>
        private (int DataOffset, int DataLength) ReadPreLoginOptionHeader(
            byte[] preLoginResponse,
            int headerOffset,
            int? expectedBytes)
        {
            if (headerOffset + PreLoginOptionHeaderSize > preLoginResponse.Length)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                    "PreLogin option header at offset {1} exceeds response length {2}.",
                    ObjectID, headerOffset, preLoginResponse.Length);
                throw SQL.ParsingErrorOffset(ParsingErrorState.CorruptedTdsStream, headerOffset);
            }

            int dataOffset = preLoginResponse[headerOffset] << 8
                | preLoginResponse[headerOffset + 1];
            int dataLength = preLoginResponse[headerOffset + 2] << 8
                | preLoginResponse[headerOffset + 3];

            if (expectedBytes.HasValue && dataLength != expectedBytes.Value)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                    "PreLogin option length {1} does not match expected length {2}.",
                    ObjectID, dataLength, expectedBytes.Value);
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, dataLength);
            }

            if (dataOffset + dataLength > preLoginResponse.Length)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                    "PreLogin option data at offset {1} with length {2} exceeds response " +
                    "length {3}.",
                    ObjectID, dataOffset, dataLength, preLoginResponse.Length);
                throw SQL.ParsingErrorOffset(ParsingErrorState.CorruptedTdsStream, dataOffset);
            }

            return (dataOffset, dataLength);
        }

        /// <summary>
        /// Records the TLS protocol negotiated by a TLS handshake that completed successfully on the
        /// in-progress login attempt. The encryption mode was already recorded when it was selected.
        /// </summary>
        private void RecordNegotiatedProtocol(SslProtocols protocol)
        {
            EncryptionInfoAccumulator accumulator = _connHandler?.EncryptionInfoAccumulator;
            if (accumulator is null)
            {
                return;
            }

#if NET
            if (protocol == SslProtocols.None && !OsConstants.IsWindows)
            {
                if (_physicalStateObj.WaitForSSLHandShakeToComplete(out SslProtocols reported) == TdsEnums.SNI_SUCCESS)
                {
                    protocol = reported;
                }
            }
#endif

            accumulator.Protocol = protocol;
        }

        /// <summary>
        /// Maps the encryption option resolved by the pre-login exchange to the encryption mode
        /// reported for the connection. Strict (TDS 8) is recorded separately, before pre-login.
        /// </summary>
        internal static SqlConnectionEncryptionMode GetEncryptionMode(EncryptionOptions option) =>
            option switch
            {
                EncryptionOptions.LOGIN => SqlConnectionEncryptionMode.LoginOnly,
                EncryptionOptions.ON => SqlConnectionEncryptionMode.Full,
                _ => SqlConnectionEncryptionMode.None,
            };

        /// <summary>
        /// Resolves the encryption option for the connection from the client's option and the
        /// encryption option of the server's pre-login response.
        /// </summary>
        private EncryptionOptions NegotiateEncryptionOption(
            EncryptionOptions clientOption,
            EncryptionOptions serverOption)
        {
            switch (clientOption)
            {
                case EncryptionOptions.OFF:
                    if (serverOption == EncryptionOptions.OFF)
                    {
                        // Only encrypt login.
                        return EncryptionOptions.LOGIN;
                    }
                    if (serverOption == EncryptionOptions.REQ)
                    {
                        // Encrypt all.
                        return EncryptionOptions.ON;
                    }
                    // NOT_SUP: No encryption.
                    return clientOption;

                case EncryptionOptions.NOT_SUP:
                    if (serverOption == EncryptionOptions.REQ)
                    {
                        // Server requires encryption, but client does not support it.
                        _physicalStateObj.AddError(new SqlError(TdsEnums.ENCRYPTION_NOT_SUPPORTED, (byte)0x00, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.EncryptionNotSupportedByClient(), "", 0));
                        _physicalStateObj.Dispose();
                        ThrowExceptionAndWarning(_physicalStateObj);
                    }
                    return clientOption;

                default:
                    // Any other client option needs encryption
                    if (serverOption == EncryptionOptions.NOT_SUP)
                    {
                        _physicalStateObj.AddError(new SqlError(TdsEnums.ENCRYPTION_NOT_SUPPORTED, (byte)0x00, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.EncryptionNotSupportedByServer(), "", 0));
                        _physicalStateObj.Dispose();
                        ThrowExceptionAndWarning(_physicalStateObj);
                    }
                    return clientOption;
            }
        }

        private PreLoginHandshakeStatus ConsumePreLoginHandshake(
            SqlConnectionEncryptOption encrypt,
            bool trustServerCert,
            bool integratedSecurity,
            out bool marsCapable,
            out bool fedAuthRequired,
            bool tlsFirst,
            string serverCertificateFilename)
        {
            // Assign default values
            marsCapable = _fMARS;
            fedAuthRequired = false;
            Debug.Assert(_physicalStateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = _physicalStateObj.TryReadNetworkPacket();
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }

            if (_physicalStateObj._inBytesRead == 0)
            {
                // If the server did not respond then something has gone wrong and we need to close the connection
                _physicalStateObj.AddError(new SqlError(0, (byte)0x00, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.PreloginError(), "", 0));
                _physicalStateObj.Dispose();
                ThrowExceptionAndWarning(_physicalStateObj);
            }

            if (_physicalStateObj.TryProcessHeader() != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }

            if (_physicalStateObj._inBytesPacket > TdsEnums.MAX_PACKET_SIZE || _physicalStateObj._inBytesPacket <= 0)
            {
                throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
            }
            byte[] payload = new byte[_physicalStateObj._inBytesPacket];

            Debug.Assert(_physicalStateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            result = _physicalStateObj.TryReadByteArray(payload, payload.Length);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }

            if (payload[0] == 0xaa)
            {
                // If the first byte is 0xAA, we are connecting to a 6.5 or earlier server, which
                // is not supported.  SQL BU DT 296425
                throw SQL.InvalidSQLServerVersionUnknown();
            }

            int offset = 0;
            int option = payload[offset++];
            bool serverSupportsEncryption = false;
            bool encryptionOptionPresent = false;
            bool terminatorFound = false;

            // The number of response bytes described by the option tokens, option headers and
            // option data read so far. A well-formed response is fully described by its options
            // and the terminator, so any mismatch with the response length means bytes that
            // belong to no option, or bytes claimed by more than one option.
            int describedBytes = 0;

            while (true)
            {
                if (option == (byte)PreLoginOptions.LASTOPT)
                {
                    terminatorFound = true;
                    describedBytes++;
                    break;
                }

                (int dataOffset, int dataLength) = ReadPreLoginOptionHeader(
                    payload, offset, GetExpectedPreLoginOptionLength(option));
                offset += PreLoginOptionHeaderSize;
                describedBytes += 1 + PreLoginOptionHeaderSize + dataLength;

                switch (option)
                {
                    case (int)PreLoginOptions.VERSION:
                        byte majorVersion = payload[dataOffset];
                        byte minorVersion = payload[dataOffset + 1];
                        int level = (payload[dataOffset + 2] << 8) |
                                             payload[dataOffset + 3];
                        break;

                    case (int)PreLoginOptions.ENCRYPT:
                        encryptionOptionPresent = true;
                        if (tlsFirst)
                        {
                            // Can skip/ignore this option's value if we are doing TDS 8.
                            break;
                        }

                        EncryptionOptions serverOption = ((EncryptionOptions)payload[dataOffset]) & EncryptionOptions.OPTIONS_MASK;

                        // Any response other than NOT_SUP means the server supports encryption.
                        serverSupportsEncryption = serverOption != EncryptionOptions.NOT_SUP;

                        _encryptionOption = NegotiateEncryptionOption(_encryptionOption, serverOption);
                        break;

                    case (int)PreLoginOptions.INSTANCE:
                        byte ERROR_INST = 0x1;
                        byte instanceResult = payload[dataOffset];

                        if (instanceResult == ERROR_INST)
                        {
                            // Check if server says ERROR_INST. That either means the cached info
                            // we used to connect is not valid or we connected to a named instance
                            // listening on default params.
                            return PreLoginHandshakeStatus.InstanceFailure;
                        }

                        break;

                    case (int)PreLoginOptions.MARS:
                        marsCapable = (payload[dataOffset] == 0 ? false : true);

                        Debug.Assert(payload[dataOffset] == 0 || payload[dataOffset] == 1, "Value for Mars PreLoginHandshake option not equal to 1 or 0!");
                        break;

                    case (int)PreLoginOptions.FEDAUTHREQUIRED:
                        // Only 0x00 and 0x01 are accepted values from the server.
                        if (payload[dataOffset] != 0x00 && payload[dataOffset] != 0x01)
                        {
                            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                                "Server sent an unexpected value for FedAuthRequired PreLogin Option. Value was {1}.", ObjectID, (int)payload[dataOffset]);
                            throw SQL.ParsingErrorValue(ParsingErrorState.FedAuthRequiredPreLoginResponseInvalidValue, (int)payload[dataOffset]);
                        }

                        // We must NOT use the response for the FEDAUTHREQUIRED PreLogin option, if the connection string option
                        // was not using the new Authentication keyword or in other words, if Authentication=NotSpecified
                        // Or an access token was supplied (AccessToken/AccessTokenCallback), which means token-based authentication is used.
                        if ((_connHandler.ConnectionOptions != null
                            && _connHandler.ConnectionOptions.Authentication != SqlAuthenticationMethod.NotSpecified)
                            || _connHandler.IsAccessTokenProvided)
                        {
                            fedAuthRequired = payload[dataOffset] == 0x01 ? true : false;
                        }
                        break;

                    case (int)PreLoginOptions.THREADID:
                    case (int)PreLoginOptions.TRACEID:
                    default:
                        // The client does not use the value of this option, and skips options it
                        // does not recognize. The header has already been validated above.
                        break;
                }

                if (offset < payload.Length)
                {
                    option = payload[offset++];
                }
                else
                {
                    break;
                }
            }

            if (!terminatorFound || describedBytes != payload.Length)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                    "PreLogin options describe {1} bytes but the response length is {2}. " +
                    "Terminator found: {3}.",
                    ObjectID, describedBytes, payload.Length, terminatorFound);
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, payload.Length);
            }

            bool tlsNegotiated = _encryptionOption == EncryptionOptions.ON ||
                _encryptionOption == EncryptionOptions.LOGIN;
            bool validateServerCertificate = !trustServerCert && !string.IsNullOrEmpty(serverCertificateFilename);

            // An explicit pin requires TLS, even when Encrypt=Optional. Strict already
            // validated the certificate in its TLS-first handshake.
            if ((tlsNegotiated && !serverSupportsEncryption) ||
                (!tlsFirst && !tlsNegotiated && validateServerCertificate))
            {
                _physicalStateObj.AddError(new SqlError(TdsEnums.ENCRYPTION_NOT_SUPPORTED, (byte)0x00, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.EncryptionNotSupportedByServer(), "", 0));
                _physicalStateObj.Dispose();
                ThrowExceptionAndWarning(_physicalStateObj);
            }

            if (tlsNegotiated)
            {
                // Configured pins apply to login-only TLS as well as full-session TLS.
                bool shouldValidateServerCert = (_encryptionOption == EncryptionOptions.ON && !trustServerCert) ||
                    (_connHandler.IsAccessTokenProvided && !trustServerCert) ||
                    validateServerCertificate;

                uint info = (shouldValidateServerCert ? TdsEnums.SNI_SSL_VALIDATE_CERTIFICATE : 0)
                    | TdsEnums.SNI_SSL_USE_SCHANNEL_CACHE;

                _physicalStateObj.EnsureNoUnreadDataBeforeTls();

                // The pre-login response selected the mode; record it before the TLS handshake.
                if (_connHandler?.EncryptionInfoAccumulator is { } encAccumulator)
                {
                    encAccumulator.Mode = GetEncryptionMode(_encryptionOption);
                }
                EnableSsl(info, encrypt, integratedSecurity, serverCertificateFilename);
            }
            else if (encrypt != SqlConnectionEncryptOption.Strict)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|INFO> {0}, " +
                    "No TLS was negotiated. PreLogin encryption option present: {1}. Server supports encryption: {2}.",
                    ObjectID, encryptionOptionPresent, serverSupportsEncryption);

                // No TLS on this connection: either the server does not support encryption with
                // Encrypt=Optional, or the client OS does not support encryption. In Strict mode TLS
                // was already established (and recorded) before pre-login.
                if (_connHandler?.EncryptionInfoAccumulator is { } encAccumulator)
                {
                    encAccumulator.Mode = GetEncryptionMode(_encryptionOption);
                }
            }

            return PreLoginHandshakeStatus.Successful;
        }

        internal void TdsLogin(
            SqlLogin rec,
            TdsEnums.FeatureExtension requestedFeatures,
            SessionData recoverySessionData,
            FederatedAuthenticationFeatureExtensionData fedAuthFeatureExtensionData,
            SqlConnectionEncryptOption encrypt)
        {
            _physicalStateObj.SetTimeoutSeconds(rec.timeout);

            Debug.Assert(recoverySessionData == null || (requestedFeatures & TdsEnums.FeatureExtension.SessionRecovery) != 0, "Recovery session data without session recovery feature request");
            Debug.Assert(TdsEnums.MAXLEN_HOSTNAME >= rec.hostName.Length, "_workstationId.Length exceeds the max length for this value");

            Debug.Assert(!(rec.useSSPI && _connHandler._fedAuthRequired), "Cannot use SSPI when server has responded 0x01 for FedAuthRequired PreLogin Option.");
            Debug.Assert(!rec.useSSPI || (requestedFeatures & TdsEnums.FeatureExtension.FedAuth) == 0, "Cannot use both SSPI and FedAuth");
            Debug.Assert(fedAuthFeatureExtensionData == null || (requestedFeatures & TdsEnums.FeatureExtension.FedAuth) != 0, "fedAuthFeatureExtensionData provided without fed auth feature request");
            Debug.Assert(fedAuthFeatureExtensionData != null || (requestedFeatures & TdsEnums.FeatureExtension.FedAuth) == 0, "Fed Auth feature requested without specifying fedAuthFeatureExtensionData.");

            Debug.Assert(rec.userName == null || (rec.userName != null && TdsEnums.MAXLEN_CLIENTID >= rec.userName.Length), "_userID.Length exceeds the max length for this value");
            Debug.Assert(rec.credential == null || (rec.credential != null && TdsEnums.MAXLEN_CLIENTID >= rec.credential.UserId.Length), "_credential.UserId.Length exceeds the max length for this value");

            Debug.Assert(rec.password == null || (rec.password != null && TdsEnums.MAXLEN_CLIENTSECRET >= rec.password.Length), "_password.Length exceeds the max length for this value");
            Debug.Assert(rec.credential == null || (rec.credential != null && TdsEnums.MAXLEN_CLIENTSECRET >= rec.credential.Password.Length), "_credential.Password.Length exceeds the max length for this value");

            Debug.Assert(rec.credential != null || rec.userName != null || rec.password != null, "cannot mix the new secure password system and the connection string based password");
            Debug.Assert(rec.newSecurePassword != null || rec.newPassword != null, "cannot have both new secure change password and string based change password");
            Debug.Assert(TdsEnums.MAXLEN_APPNAME >= rec.applicationName.Length, "_applicationName.Length exceeds the max length for this value");
            Debug.Assert(TdsEnums.MAXLEN_SERVERNAME >= rec.serverName.Length, "_dataSource.Length exceeds the max length for this value");
            Debug.Assert(TdsEnums.MAXLEN_LANGUAGE >= rec.language.Length, "_currentLanguage .Length exceeds the max length for this value");
            Debug.Assert(TdsEnums.MAXLEN_DATABASE >= rec.database.Length, "_initialCatalog.Length exceeds the max length for this value");
            Debug.Assert(TdsEnums.MAXLEN_ATTACHDBFILE >= rec.attachDBFilename.Length, "_attachDBFileName.Length exceeds the max length for this value");

            Debug.Assert(_connHandler != null, "SqlConnectionInternalTds handler can not be null at this point.");
            _connHandler!.TimeoutErrorInternal.EndPhase(SqlConnectionTimeoutErrorPhase.LoginBegin);
            _connHandler.TimeoutErrorInternal.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.ProcessConnectionAuth);

            // get the password up front to use in sspi logic below
            byte[] encryptedPassword = null;
            byte[] encryptedChangePassword = null;
            int encryptedPasswordLengthInBytes;
            int encryptedChangePasswordLengthInBytes;
            bool useFeatureExt = (requestedFeatures != TdsEnums.FeatureExtension.None);

            string userName;

            if (rec.credential != null)
            {
                userName = rec.credential.UserId;
                encryptedPasswordLengthInBytes = rec.credential.Password.Length * 2;
            }
            else
            {
                userName = rec.userName;
                encryptedPassword = TdsParserStaticMethods.ObfuscatePassword(rec.password);
                encryptedPasswordLengthInBytes = encryptedPassword.Length;  // password in clear text is already encrypted and its length is in byte
            }

            if (rec.newSecurePassword != null)
            {
                encryptedChangePasswordLengthInBytes = rec.newSecurePassword.Length * 2;
            }
            else
            {
                encryptedChangePassword = TdsParserStaticMethods.ObfuscatePassword(rec.newPassword);
                encryptedChangePasswordLengthInBytes = encryptedChangePassword.Length;
            }

            // set the message type
            _physicalStateObj._outputMessageType = TdsEnums.MT_LOGIN7;

            // length in bytes
            int length = TdsEnums.SQL2005_LOG_REC_FIXED_LEN;

            // Obtain the client interface name.
            string clientInterfaceName = DbConnectionStringDefaults.ApplicationName;
            Debug.Assert(clientInterfaceName.Length <= TdsEnums.MAXLEN_CLIENTINTERFACE);

            // add up variable-len portions (multiply by 2 for byte len of char strings)
            checked
            {
                length += (rec.hostName.Length + rec.applicationName.Length +
                            rec.serverName.Length + clientInterfaceName.Length +
                            rec.language.Length + rec.database.Length +
                            rec.attachDBFilename.Length) * 2;
                if (useFeatureExt)
                {
                    length += 4;
                }
            }

            // allocate memory for SSPI variables
            ArrayBufferWriter<byte> sspiWriter = null;

            try
            {
                // only add lengths of password and username if not using SSPI or requesting federated authentication info
                if (!rec.useSSPI && !(_connHandler._federatedAuthenticationInfoRequested || _connHandler._federatedAuthenticationRequested))
                {
                    checked
                    {
                        length += (userName.Length * 2) + encryptedPasswordLengthInBytes
                        + encryptedChangePasswordLengthInBytes;
                    }
                }
                else
                {
                    if (rec.useSSPI)
                    {
                        sspiWriter = ObjectPools.BufferWriter.Rent();

                        // Call helper function for SSPI data and actual length.
                        // Since we don't have SSPI data from the server, send null for the
                        // byte[] buffer and 0 for the int length.
                        Debug.Assert(SniContext.Snix_Login == _physicalStateObj.SniContext, $"Unexpected SniContext. Expecting Snix_Login, actual value is '{_physicalStateObj.SniContext}'");
                        _physicalStateObj.SniContext = SniContext.Snix_LoginSspi;
                        _authenticationProvider.WriteSSPIContext(ReadOnlySpan<byte>.Empty, sspiWriter);

                        _physicalStateObj.SniContext = SniContext.Snix_Login;

                        checked
                        {
                            length += (int)sspiWriter.WrittenCount;
                        }
                    }
                }

                int feOffset = length;
                // Capture the payload once so the length reserved below and the
                // bytes written by WriteLoginData can never disagree.
                ReadOnlyMemory<byte> userAgent = UserAgent.GetUcs2Bytes(rec.appId);
                // calculate and reserve the required bytes for the featureEx
                length = ApplyFeatureExData(
                    requestedFeatures,
                    recoverySessionData,
                    fedAuthFeatureExtensionData,
                    userAgent,
                    useFeatureExt,
                    length
                    );

                WriteLoginData(rec,
                               requestedFeatures,
                               recoverySessionData,
                               fedAuthFeatureExtensionData,
                               encrypt,
                               encryptedPassword,
                               encryptedChangePassword,
                               encryptedPasswordLengthInBytes,
                               encryptedChangePasswordLengthInBytes,
                               useFeatureExt,
                               userName,
                               length,
                               feOffset,
                               clientInterfaceName,
                               sspiWriter is { } ? sspiWriter.WrittenSpan : ReadOnlySpan<byte>.Empty,
                               userAgent);
            }
            finally
            {
                if (sspiWriter is not null)
                {
                    ObjectPools.BufferWriter.Return(sspiWriter);
                }
            }

            _physicalStateObj.WritePacket(TdsEnums.HARDFLUSH);
            _physicalStateObj.ResetSecurePasswordsInformation();     // Password information is needed only from Login process; done with writing login packet and should clear information
            _physicalStateObj.HasPendingData = true;
            _physicalStateObj._messageStatus = 0;
        }
    }
}
