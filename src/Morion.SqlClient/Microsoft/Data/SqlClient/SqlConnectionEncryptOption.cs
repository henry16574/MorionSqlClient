// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;

namespace Microsoft.Data.SqlClient
{
    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/SqlConnectionEncryptOption/*'/>
    public sealed class SqlConnectionEncryptOption
    {
        private const string TRUE = "True";
        private const string FALSE = "False";
        private const string STRICT = "Strict";
        private const string TRUE_LOWER = "true";
        private const string YES_LOWER = "yes";
        private const string MANDATORY_LOWER = "mandatory";
        private const string FALSE_LOWER = "false";
        private const string NO_LOWER = "no";
        private const string OPTIONAL_LOWER = "optional";
        private const string STRICT_LOWER = "strict";
        private readonly string _value;
        private static readonly SqlConnectionEncryptOption s_optional = new(FALSE);
        private static readonly SqlConnectionEncryptOption s_mandatory = new(TRUE);
        private static readonly SqlConnectionEncryptOption s_strict = new(STRICT);

        private SqlConnectionEncryptOption(string value)
        {
            _value = value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/Parse/*' />
        public static SqlConnectionEncryptOption Parse(string value)
        {
            if (TryParse(value, out SqlConnectionEncryptOption result))
            {
                return result;
            }
            else
            {
                throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.Encrypt);
            }
        }

        internal static SqlConnectionEncryptOption Parse(bool value)
        {
            return value ? Mandatory : Optional;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/TryParse/*' />
        public static bool TryParse(string value, out SqlConnectionEncryptOption result)
        {
            if (value is null)
            {
                result = null;
                return false;
            }
            return TryParse(value.AsSpan(), out result);
        }

        internal static bool TryParse(ReadOnlySpan<char> value, out SqlConnectionEncryptOption result)
        {
            if (value.Equals(TRUE_LOWER, StringComparison.OrdinalIgnoreCase)
                || value.Equals(YES_LOWER, StringComparison.OrdinalIgnoreCase)
                || value.Equals(MANDATORY_LOWER, StringComparison.OrdinalIgnoreCase))
            {
                result = Mandatory;
                return true;
            }

            if (value.Equals(FALSE_LOWER, StringComparison.OrdinalIgnoreCase)
                || value.Equals(NO_LOWER, StringComparison.OrdinalIgnoreCase)
                || value.Equals(OPTIONAL_LOWER, StringComparison.OrdinalIgnoreCase))
            {
                result = Optional;
                return true;
            }

            if (value.Equals(STRICT_LOWER, StringComparison.OrdinalIgnoreCase))
            {
                result = Strict;
                return true;
            }

            result = null;
            return false;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/Optional/*' />
        public static SqlConnectionEncryptOption Optional => s_optional;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/Mandatory/*' />
        public static SqlConnectionEncryptOption Mandatory => s_mandatory;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/Strict/*' />
        public static SqlConnectionEncryptOption Strict => s_strict;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/BoolToOption/*' />
        public static implicit operator SqlConnectionEncryptOption(bool value) => value ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/OptionToBool/*' />
        public static implicit operator bool(SqlConnectionEncryptOption value) => !Optional.Equals(value);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/ToString/*' />
        public override string ToString() => _value;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/Equals/*' />
        public override bool Equals(object obj)
        {
            if (obj != null &&
                obj is SqlConnectionEncryptOption option)
            {
                return _value.Equals(option._value);
            }

            return false;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionEncryptOption.xml' path='docs/members[@name="SqlConnectionEncryptOption"]/GetHashCode/*' />
        public override int GetHashCode()
        {
            return _value.GetHashCode();
        }
    }

}
