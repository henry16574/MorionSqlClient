// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Runtime.CompilerServices;
using Microsoft.Data.Common;

namespace Microsoft.Data.Common.ConnectionString
{
    /// <summary>
    /// Zero-allocation <c>ref struct</c> tokenizer matching <c>SqlConnectionOptions.GetKeyValuePair</c>
    /// grammar, quoting, whitespace trimming, null-termination, and syntax-error indices exactly.
    /// </summary>
    internal ref struct ConnectionStringSpanParser
    {
        private enum ParserState
        {
            NothingYet = 1,
            Key,
            KeyEqual,
            KeyEnd,
            UnquotedValue,
            DoubleQuoteValue,
            DoubleQuoteValueQuote,
            SingleQuoteValue,
            SingleQuoteValueQuote,
            QuotedValueEnd,
            NullTermination,
        }

        private readonly ReadOnlySpan<char> _input;
        private ValueStringBuilder _keyScratch;
        private ValueStringBuilder _valScratch;
        private int _pos;

        private bool _keyInScratch;
        private bool _valInScratch;
        private int _keyStart;
        private int _keyLength;
        private int _valStart;
        private int _valLength;
        private bool _hasValue;
        private int _pairStart;
        private int _pairLength;

        internal ConnectionStringSpanParser(ReadOnlySpan<char> input, Span<char> keyBuf, Span<char> valBuf)
        {
            _input = input;
            _keyScratch = new ValueStringBuilder(keyBuf);
            _valScratch = new ValueStringBuilder(valBuf);
            _pos = 0;
            _keyInScratch = false;
            _valInScratch = false;
            _keyStart = 0;
            _keyLength = 0;
            _valStart = 0;
            _valLength = 0;
            _hasValue = false;
            _pairStart = 0;
            _pairLength = 0;
        }

        internal readonly ReadOnlySpan<char> CurrentKey =>
            _keyInScratch ? _keyScratch.RawSpan.Slice(0, _keyLength) : _input.Slice(_keyStart, _keyLength);

        internal readonly ReadOnlySpan<char> CurrentValue =>
            !_hasValue ? ReadOnlySpan<char>.Empty
            : (_valInScratch ? _valScratch.RawSpan.Slice(0, _valLength) : _input.Slice(_valStart, _valLength));

        internal readonly bool HasValue => _hasValue;
        internal readonly bool ValueInScratch => _valInScratch;
        internal readonly int ValueStart => _valStart;
        internal readonly int ValueLength => _valLength;
        internal readonly int PairStart => _pairStart;
        internal readonly int PairLength => _pairLength;

        internal void Dispose()
        {
            _keyScratch.Dispose();
            _valScratch.Dispose();
        }

        internal bool TryReadNext()
        {
            ReadOnlySpan<char> input = _input;
            int length = input.Length;
            int currentPosition = _pos;
            _keyInScratch = false;
            _valInScratch = false;
            _keyStart = 0;
            _keyLength = 0;
            _valStart = 0;
            _valLength = 0;
            _hasValue = false;

            if (currentPosition >= length)
            {
                _pairStart = currentPosition;
                _pairLength = 0;
                return false;
            }

            int originalStart = currentPosition;
            int startPosition = currentPosition;
            _keyScratch.Clear();
            _valScratch.Clear();
            bool keyFromInput = true;
            int kStart = -1;
            int kEnd = -1;
            bool valueFromInput = true;
            int vStart = -1;
            int vEnd = -1;
            bool keyMaterialized = false;
            bool valueMaterialized = false;

            char currentChar = '\0';
            ParserState parserState = ParserState.NothingYet;

            for (; currentPosition < length; ++currentPosition)
            {
                currentChar = input[currentPosition];

                switch (parserState)
                {
                    case ParserState.NothingYet:
                        if ((';' == currentChar) || char.IsWhiteSpace(currentChar))
                        {
                            continue;
                        }
                        if ('\0' == currentChar)
                        {
                            parserState = ParserState.NullTermination;
                            continue;
                        }
                        if (char.IsControl(currentChar))
                        {
                            throw ADP.ConnectionStringSyntax(startPosition);
                        }
                        startPosition = currentPosition;
                        if ('=' != currentChar)
                        {
                            parserState = ParserState.Key;
                            kStart = currentPosition;
                            kEnd = currentPosition + 1;
                            break;
                        }
                        else
                        {
                            parserState = ParserState.KeyEqual;
                            continue;
                        }

                    case ParserState.Key:
                        if ('=' == currentChar)
                        {
                            parserState = ParserState.KeyEqual;
                            continue;
                        }
                        if (char.IsWhiteSpace(currentChar))
                        {
                            if (keyFromInput) kEnd = currentPosition + 1;
                            break;
                        }
                        if (char.IsControl(currentChar))
                        {
                            throw ADP.ConnectionStringSyntax(startPosition);
                        }
                        if (keyFromInput) kEnd = currentPosition + 1;
                        break;

                    case ParserState.KeyEqual:
                        if ('=' == currentChar)
                        {
                            parserState = ParserState.Key;
                            if (kStart < 0)
                            {
                                kStart = currentPosition;
                                kEnd = currentPosition + 1;
                                keyFromInput = true;
                            }
                            else if (keyFromInput && kEnd == currentPosition)
                            {
                                kEnd = currentPosition + 1;
                            }
                            else
                            {
                                if (keyFromInput)
                                {
                                    _keyScratch.Append(input.Slice(kStart, kEnd - kStart));
                                    keyFromInput = false;
                                }
                                _keyScratch.Append('=');
                            }
                            break;
                        }
                        FinalizeKey(input, keyFromInput, kStart, kEnd);
                        keyMaterialized = true;
                        if (_keyLength == 0)
                        {
                            throw ADP.ConnectionStringSyntax(startPosition);
                        }
                        parserState = ParserState.KeyEnd;
                        goto case ParserState.KeyEnd;

                    case ParserState.KeyEnd:
                        if (char.IsWhiteSpace(currentChar))
                        {
                            continue;
                        }
                        if ('\'' == currentChar)
                        {
                            parserState = ParserState.SingleQuoteValue;
                            vStart = currentPosition + 1;
                            vEnd = vStart;
                            valueFromInput = true;
                            continue;
                        }
                        if ('"' == currentChar)
                        {
                            parserState = ParserState.DoubleQuoteValue;
                            vStart = currentPosition + 1;
                            vEnd = vStart;
                            valueFromInput = true;
                            continue;
                        }
                        if (';' == currentChar || '\0' == currentChar)
                        {
                            goto ParserExit;
                        }
                        if (char.IsControl(currentChar))
                        {
                            throw ADP.ConnectionStringSyntax(startPosition);
                        }
                        parserState = ParserState.UnquotedValue;
                        vStart = currentPosition;
                        vEnd = currentPosition + 1;
                        valueFromInput = true;
                        break;

                    case ParserState.UnquotedValue:
                        if (char.IsWhiteSpace(currentChar))
                        {
                            vEnd = currentPosition + 1;
                            break;
                        }
                        if (char.IsControl(currentChar) || ';' == currentChar)
                        {
                            goto ParserExit;
                        }
                        vEnd = currentPosition + 1;
                        break;

                    case ParserState.DoubleQuoteValue:
                        if ('"' == currentChar)
                        {
                            parserState = ParserState.DoubleQuoteValueQuote;
                            continue;
                        }
                        if ('\0' == currentChar)
                        {
                            throw ADP.ConnectionStringSyntax(startPosition);
                        }
                        if (valueFromInput)
                        {
                            vEnd = currentPosition + 1;
                        }
                        else
                        {
                            _valScratch.Append(currentChar);
                        }
                        break;

                    case ParserState.DoubleQuoteValueQuote:
                        if ('"' == currentChar)
                        {
                            parserState = ParserState.DoubleQuoteValue;
                            if (valueFromInput)
                            {
                                _valScratch.Append(input.Slice(vStart, vEnd - vStart));
                                valueFromInput = false;
                            }
                            _valScratch.Append('"');
                            break;
                        }
                        FinalizeValue(valueFromInput, vStart, vEnd);
                        _hasValue = true;
                        valueMaterialized = true;
                        parserState = ParserState.QuotedValueEnd;
                        goto case ParserState.QuotedValueEnd;

                    case ParserState.SingleQuoteValue:
                        if ('\'' == currentChar)
                        {
                            parserState = ParserState.SingleQuoteValueQuote;
                            continue;
                        }
                        if ('\0' == currentChar)
                        {
                            throw ADP.ConnectionStringSyntax(startPosition);
                        }
                        if (valueFromInput)
                        {
                            vEnd = currentPosition + 1;
                        }
                        else
                        {
                            _valScratch.Append(currentChar);
                        }
                        break;

                    case ParserState.SingleQuoteValueQuote:
                        if ('\'' == currentChar)
                        {
                            parserState = ParserState.SingleQuoteValue;
                            if (valueFromInput)
                            {
                                _valScratch.Append(input.Slice(vStart, vEnd - vStart));
                                valueFromInput = false;
                            }
                            _valScratch.Append('\'');
                            break;
                        }
                        FinalizeValue(valueFromInput, vStart, vEnd);
                        _hasValue = true;
                        valueMaterialized = true;
                        parserState = ParserState.QuotedValueEnd;
                        goto case ParserState.QuotedValueEnd;

                    case ParserState.QuotedValueEnd:
                        if (char.IsWhiteSpace(currentChar))
                        {
                            continue;
                        }
                        if (';' == currentChar)
                        {
                            goto ParserExit;
                        }
                        if ('\0' == currentChar)
                        {
                            parserState = ParserState.NullTermination;
                            continue;
                        }
                        throw ADP.ConnectionStringSyntax(startPosition);

                    case ParserState.NullTermination:
                        if ('\0' == currentChar || char.IsWhiteSpace(currentChar))
                        {
                            continue;
                        }
                        throw ADP.ConnectionStringSyntax(currentPosition);

                    default:
                        throw ADP.InternalError(ADP.InternalErrorCode.InvalidParserState1);
                }

                if (parserState == ParserState.Key && !keyFromInput && currentChar != '=')
                {
                    _keyScratch.Append(currentChar);
                }
            }

        ParserExit:
            switch (parserState)
            {
                case ParserState.Key:
                case ParserState.DoubleQuoteValue:
                case ParserState.SingleQuoteValue:
                    throw ADP.ConnectionStringSyntax(startPosition);

                case ParserState.KeyEqual:
                    FinalizeKey(input, keyFromInput, kStart, kEnd);
                    keyMaterialized = true;
                    if (_keyLength == 0)
                    {
                        throw ADP.ConnectionStringSyntax(startPosition);
                    }
                    break;

                case ParserState.UnquotedValue:
                    int trimmedLen = TrimEndWhiteSpaceLength(input.Slice(vStart, vEnd - vStart));
                    _valInScratch = false;
                    _valStart = vStart;
                    _valLength = trimmedLen;
                    _hasValue = true;
                    if (trimmedLen > 0)
                    {
                        char last = input[vStart + trimmedLen - 1];
                        if ('\'' == last || '"' == last)
                        {
                            throw ADP.ConnectionStringSyntax(startPosition);
                        }
                    }
                    break;

                case ParserState.DoubleQuoteValueQuote:
                case ParserState.SingleQuoteValueQuote:
                case ParserState.QuotedValueEnd:
                    if (!valueMaterialized)
                    {
                        FinalizeValue(valueFromInput, vStart, vEnd);
                        _hasValue = true;
                    }
                    break;

                case ParserState.NothingYet:
                case ParserState.KeyEnd:
                case ParserState.NullTermination:
                    break;

                default:
                    throw ADP.InternalError(ADP.InternalErrorCode.InvalidParserState2);
            }

            if (currentPosition < length && ';' == currentChar)
            {
                currentPosition++;
            }

            _pos = currentPosition;
            _pairStart = originalStart;
            _pairLength = currentPosition - originalStart;
            return keyMaterialized && _keyLength > 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FinalizeKey(ReadOnlySpan<char> input, bool keyFromInput, int kStart, int kEnd)
        {
            if (keyFromInput)
            {
                _keyInScratch = false;
                if (kStart < 0 || kEnd <= kStart)
                {
                    _keyStart = 0;
                    _keyLength = 0;
                    return;
                }
                _keyStart = kStart;
                _keyLength = TrimEndWhiteSpaceLength(input.Slice(kStart, kEnd - kStart));
                return;
            }

            _keyInScratch = true;
            _keyStart = 0;
            int trimmed = TrimEndWhiteSpaceLength(_keyScratch.RawSpan);
            _keyScratch.Length = trimmed;
            _keyLength = trimmed;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FinalizeValue(bool valueFromInput, int vStart, int vEnd)
        {
            if (valueFromInput)
            {
                _valInScratch = false;
                _valStart = vStart;
                _valLength = vEnd - vStart;
                return;
            }

            _valInScratch = true;
            _valStart = 0;
            _valLength = _valScratch.Length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int TrimEndWhiteSpaceLength(ReadOnlySpan<char> span)
        {
            int end = span.Length;
            while (end > 0 && char.IsWhiteSpace(span[end - 1]))
            {
                end--;
            }
            return end;
        }
    }
}
