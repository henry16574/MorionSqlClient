// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Common;

// NOTE: The current Microsoft.VSDesigner editor attributes are implemented for System.Data.SqlClient, and are not publicly available.
// New attributes that are designed to work with Microsoft.Data.SqlClient and are publicly documented should be included in future.
namespace Microsoft.Data.SqlClient
{
    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/SqlParameterCollection/*' />
    [
    ListBindable(false)
    ]
    public sealed partial class SqlParameterCollection : DbParameterCollection
    {
        private List<SqlParameter> _items;
        private SqlParameter _singleItem;
        private bool _isDirty;
        private int _structureVersion;

        internal SqlParameterCollection() : base()
        {
        }

        internal SqlParameterCollection(int capacity)
            : this()
        {
            _items = new List<SqlParameter>(Math.Max(capacity, 1));
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/ItemIndex/*' />
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public new SqlParameter this[int index]
        {
            get => (SqlParameter)GetParameter(index);
            set => SetParameter(index, value);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/ItemParameterName/*' />
        [
        Browsable(false),
        DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)
        ]
        public new SqlParameter this[string parameterName]
        {
            get => (SqlParameter)GetParameter(parameterName);
            set => SetParameter(parameterName, value);
        }

        #if NETFRAMEWORK
        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/AddParameterNameValue/*'/>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [Obsolete("Add(String parameterName, Object value) has been deprecated.  Use AddWithValue(String parameterName, Object value).  http://go.microsoft.com/fwlink/?linkid=14202", false)]
        public SqlParameter Add(string parameterName, object value) => AddWithValue(parameterName, value);
        #endif

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/AddValue1/*' />
        public SqlParameter Add(SqlParameter value)
        {
            Add((object)value);
            return value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/AddWithValue/*' />
        public SqlParameter AddWithValue(string parameterName, object value) => Add(new SqlParameter(parameterName, value));

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/AddParameterNameSqlDbType/*' />
        public SqlParameter Add(string parameterName, SqlDbType sqlDbType) => Add(new SqlParameter(parameterName, sqlDbType));

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/AddParameterNameSqlDbTypeSize/*' />
        public SqlParameter Add(string parameterName, SqlDbType sqlDbType, int size) => Add(new SqlParameter(parameterName, sqlDbType, size));

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/AddParameterNameSqlDbTypeSizeSourceColumn/*' />
        public SqlParameter Add(string parameterName, SqlDbType sqlDbType, int size, string sourceColumn) => Add(new SqlParameter(parameterName, sqlDbType, size, sourceColumn));

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/AddRangeValues2/*' />
        public void AddRange(SqlParameter[] values) => AddRange((Array)values);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/ContainsValue3/*' />
        public override bool Contains(string value) => IndexOf(value) != -1;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/ContainsValue1/*' />
        public bool Contains(SqlParameter value) => IndexOf(value) != -1;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/CopyToArrayIndex2/*' />
        public void CopyTo(SqlParameter[] array, int index) => CopyTo((Array)array, index);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/IndexOfValue1/*' />
        public int IndexOf(SqlParameter value) => IndexOf((object)value);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/InsertIndexValue1/*' />
        public void Insert(int index, SqlParameter value) => Insert(index, (object)value);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/RemoveValue1/*' />
        public void Remove(SqlParameter value) => Remove((object)value);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/Count/*' />
        public override int Count => _items != null ? _items.Count : (_singleItem != null ? 1 : 0);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/IsFixedSize/*' />
        public override bool IsFixedSize => false;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/IsReadOnly/*' />
        public override bool IsReadOnly => false;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/IsSynchronized/*' />
        public override bool IsSynchronized => false;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/SyncRoot/*' />
        public override object SyncRoot => ((System.Collections.ICollection)InnerList).SyncRoot;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/AddValue2/*' />
        [EditorBrowsable(EditorBrowsableState.Never)]
        public override int Add(object value)
        {
            IsDirty = true;
            ValidateType(value);
            Validate(-1, value);
            SqlParameter param = (SqlParameter)value;
            if (_items != null)
            {
                _items.Add(param);
                _structureVersion++;
                return _items.Count - 1;
            }
            if (_singleItem == null)
            {
                _singleItem = param;
                _structureVersion++;
                return 0;
            }
            List<SqlParameter> list = InnerList;
            list.Add(param);
            _structureVersion++;
            return list.Count - 1;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/AddRangeValues1/*' />
        public override void AddRange(Array values)
        {
            IsDirty = true;
            if (values == null)
            {
                throw ADP.ArgumentNull(nameof(values));
            }
            foreach (object value in values)
            {
                ValidateType(value);
            }
            if (values.Length == 0)
            {
                _structureVersion++;
                return;
            }
            if (values.Length == 1 && _items == null && _singleItem == null)
            {
                SqlParameter single = (SqlParameter)values.GetValue(0);
                Validate(-1, single);
                _singleItem = single;
                _structureVersion++;
                return;
            }
            List<SqlParameter> list = InnerList;
            foreach (SqlParameter value in values)
            {
                Validate(-1, value);
                list.Add(value);
            }
            _structureVersion++;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/Clear/*' />
        public override void Clear()
        {
            IsDirty = true;
            _structureVersion++;
            if (_items != null)
            {
                foreach (SqlParameter item in _items)
                {
                    item.ResetParent();
                }
                _items.Clear();
            }
            else if (_singleItem != null)
            {
                _singleItem.ResetParent();
                _singleItem = null;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/ContainsValue2/*' />
        public override bool Contains(object value) => IndexOf(value) != -1;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/CopyToArrayIndex1/*' />
        public override void CopyTo(Array array, int index)
        {
            if (_items != null)
            {
                ((System.Collections.ICollection)_items).CopyTo(array, index);
                return;
            }

            if (array == null)
            {
                throw ADP.ArgumentNull(nameof(array));
            }
            if (array.Rank != 1)
            {
                throw ADP.Argument("Only single dimensional arrays are supported for the requested action.", nameof(array));
            }
            if (array.GetLowerBound(0) != 0)
            {
                throw ADP.Argument("The lower bound of target array must be zero.", nameof(array));
            }
            if (index < 0)
            {
                throw ADP.ArgumentOutOfRange(nameof(index));
            }

            int count = _singleItem != null ? 1 : 0;
            if (array.Length - index < count)
            {
                throw ADP.Argument("Destination array was not long enough. Check the destination index, length, and the array's lower bounds.", nameof(array));
            }

            if (_singleItem != null)
            {
                if (array is SqlParameter[] typedArray)
                {
                    typedArray[index] = _singleItem;
                }
                else
                {
                    try
                    {
                        array.SetValue(_singleItem, index);
                    }
                    catch (InvalidCastException ex)
                    {
                        throw ADP.Argument(ex.Message, ex);
                    }
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/GetEnumerator/*' />
        public override System.Collections.IEnumerator GetEnumerator()
        {
            if (_items != null)
            {
                return ((System.Collections.ICollection)_items).GetEnumerator();
            }
            if (_singleItem != null)
            {
                return new SingleItemEnumerator(_singleItem);
            }
            return Array.Empty<SqlParameter>().GetEnumerator();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/IndexOfParameterName/*' />
        public override int IndexOf(string parameterName)
        {
            if (_items != null)
            {
                List<SqlParameter> items = _items;
                for (int i = 0; i < items.Count; i++)
                {
                    if (parameterName == items[i].ParameterName)
                    {
                        return i;
                    }
                }
                for (int i = 0; i < items.Count; i++)
                {
                    if (CultureInfo.CurrentCulture.CompareInfo.Compare(parameterName, items[i].ParameterName, ADP.DefaultCompareOptions) == 0)
                    {
                        return i;
                    }
                }
            }
            else if (_singleItem != null)
            {
                string existingName = _singleItem.ParameterName;
                if (parameterName == existingName ||
                    CultureInfo.CurrentCulture.CompareInfo.Compare(parameterName, existingName, ADP.DefaultCompareOptions) == 0)
                {
                    return 0;
                }
            }
            return -1;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/IndexOfValue2/*' />
        public override int IndexOf(object value)
        {
            if (value != null)
            {
                ValidateType(value);

                if (_items != null)
                {
                    List<SqlParameter> items = _items;
                    int count = items.Count;
                    for (int i = 0; i < count; i++)
                    {
                        if (value == items[i])
                        {
                            return i;
                        }
                    }
                }
                else if (value == _singleItem)
                {
                    return 0;
                }
            }
            return -1;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/InsertIndexValue2/*' />
        public override void Insert(int index, object value)
        {
            IsDirty = true;
            ValidateType(value);
            Validate(-1, (SqlParameter)value);
            if (_items == null && _singleItem == null && index == 0)
            {
                _singleItem = (SqlParameter)value;
                _structureVersion++;
                return;
            }
            InnerList.Insert(index, (SqlParameter)value);
            _structureVersion++;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/RemoveValue2/*' />
        public override void Remove(object value)
        {
            IsDirty = true;
            ValidateType(value);
            int index = IndexOf(value);
            if (index != -1)
            {
                RemoveIndex(index);
            }
            else if (((SqlParameter)value).CompareExchangeParent(null, this) != this)
            {
                throw ADP.CollectionRemoveInvalidObject(typeof(SqlParameter), this);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/RemoveAtIndex/*' />
        public override void RemoveAt(int index)
        {
            IsDirty = true;

            // IList.RemoveAt documents ArgumentOutOfRangeException when "index is not a valid index in the IList";
            // the indexer keeps the IndexOutOfRangeException that SqlParameterCollection.Item[Int32] documents.
            if ((index < 0) || (Count <= index))
            {
                throw ADP.ArgumentOutOfRange(
                    StringsHelper.GetString(Strings.ADP_CollectionIndexInt32, index.ToString(CultureInfo.InvariantCulture), GetType().Name, Count.ToString(CultureInfo.InvariantCulture)),
                    nameof(index));
            }

            RemoveIndex(index);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/RemoveAtParameterName/*' />
        public override void RemoveAt(string parameterName)
        {
            IsDirty = true;
            int index = CheckName(parameterName);
            RemoveIndex(index);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/SetParameterIndexValue/*' />
        protected override void SetParameter(int index, DbParameter value)
        {
            IsDirty = true;
            RangeCheck(index);
            Replace(index, value);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/SetParameterParameterNameValue/*' />
        protected override void SetParameter(string parameterName, DbParameter value)
        {
            IsDirty = true;
            int index = IndexOf(parameterName);
            if (index < 0)
            {
                throw ADP.ParametersSourceIndex(parameterName, this, typeof(SqlParameter));
            }
            Replace(index, value);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/GetParameterIndex/*' />
        protected override DbParameter GetParameter(int index)
        {
            RangeCheck(index);
            return _items != null ? _items[index] : _singleItem;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameterCollection.xml' path='docs/members[@name="SqlParameterCollection"]/GetParameterParameterName/*' />
        protected override DbParameter GetParameter(string parameterName)
        {
            int index = IndexOf(parameterName);
            if (index < 0)
            {
                throw ADP.ParametersSourceIndex(parameterName, this, typeof(SqlParameter));
            }
            return _items != null ? _items[index] : _singleItem;
        }

        private List<SqlParameter> InnerList
        {
            get
            {
                List<SqlParameter> items = _items;

                if (items == null)
                {
                    items = new List<SqlParameter>();
                    if (_singleItem != null)
                    {
                        items.Add(_singleItem);
                        _singleItem = null;
                    }
                    _items = items;
                }
                return items;
            }
        }

        internal bool IsDirty
        {
            get => _isDirty;
            set => _isDirty = value;
        }

        internal int StructureVersion => _structureVersion;

        internal List<SqlParameter> InternalItems => InnerList;

        internal SqlParameter InternalGet(int index) => _items != null ? _items[index] : _singleItem;

        internal void AddOrmSlotFast(SqlParameter parameter)
        {
            IsDirty = true;
            _structureVersion++;
            parameter.SetParentFast(this);
            if (_items != null)
            {
                _items.Add(parameter);
            }
            else if (_singleItem == null)
            {
                _singleItem = parameter;
            }
            else
            {
                InnerList.Add(parameter);
            }
        }

        internal SqlParameter ReplaceOrmSlotFast(int index, SqlParameter newParameter)
        {
            IsDirty = true;
            _structureVersion++;
            SqlParameter oldParameter;
            if (_items != null)
            {
                List<SqlParameter> items = _items;
                oldParameter = items[index];
                items[index] = newParameter;
            }
            else
            {
                Debug.Assert(index == 0 && _singleItem != null);
                oldParameter = _singleItem;
                _singleItem = newParameter;
            }
            newParameter.SetParentFast(this);
            oldParameter.ResetParent();
            return oldParameter;
        }

        internal void SetOrmSlotRaw(int index, SqlParameter parameter)
        {
            if (_items != null)
            {
                _items[index] = parameter;
            }
            else
            {
                Debug.Assert(index == 0);
                _singleItem = parameter;
            }
        }

        internal void RemoveAtOrmFast(int index)
        {
            if (_items != null)
            {
                _items.RemoveAt(index);
            }
            else
            {
                Debug.Assert(index == 0 && _singleItem != null);
                _singleItem = null;
            }
        }

        internal void TruncateOrmSlots(int keptCount)
        {
            if (_items != null)
            {
                _items.RemoveRange(keptCount, _items.Count - keptCount);
            }
            else if (keptCount == 0)
            {
                _singleItem = null;
            }
        }

        internal void ClearOrmFast()
        {
            if (_items != null)
            {
                _items.Clear();
            }
            else
            {
                _singleItem = null;
            }
        }

        internal void NotifyOrmStructureChanged()
        {
            IsDirty = true;
            _structureVersion++;
        }

        private void RangeCheck(int index)
        {
            if ((index < 0) || (Count <= index))
            {
                throw ADP.ParametersMappingIndex(index, this);
            }
        }

        private int CheckName(string parameterName)
        {
            int index = IndexOf(parameterName);
            if (index < 0)
            {
                throw ADP.ParametersSourceIndex(parameterName, this, typeof(SqlParameter));
            }
            return index;
        }

        private void RemoveIndex(int index)
        {
            Debug.Assert((0 <= index) && (index < Count), "RemoveIndex, invalid");
            SqlParameter item;
            if (_items != null)
            {
                item = _items[index];
                _items.RemoveAt(index);
            }
            else
            {
                item = _singleItem;
                _singleItem = null;
            }
            _structureVersion++;
            item.ResetParent();
        }

        private void Replace(int index, object newValue)
        {
            Debug.Assert((0 <= index) && (index < Count), "Replace Index invalid");
            ValidateType(newValue);
            Validate(index, newValue);
            SqlParameter item;
            if (_items != null)
            {
                item = _items[index];
                _items[index] = (SqlParameter)newValue;
            }
            else
            {
                item = _singleItem;
                _singleItem = (SqlParameter)newValue;
            }
            _structureVersion++;
            item.ResetParent();
        }

        private sealed class SingleItemEnumerator : System.Collections.IEnumerator
        {
            private readonly SqlParameter _item;
            private int _state; // 0 = before, 1 = on item, 2 = after

            internal SingleItemEnumerator(SqlParameter item) => _item = item;

            public object Current => _state == 1 ? _item : throw new InvalidOperationException();

            public bool MoveNext()
            {
                if (_state == 0)
                {
                    _state = 1;
                    return true;
                }
                _state = 2;
                return false;
            }

            public void Reset() => _state = 0;
        }


        private void Validate(int index, object value)
        {
            if (value == null)
            {
                throw ADP.ParameterNull(nameof(value), this, typeof(SqlParameter));
            }

            object parent = ((SqlParameter)value).CompareExchangeParent(this, null);
            if (parent != null)
            {
                if (this != parent)
                {
                    throw ADP.ParametersIsNotParent(typeof(SqlParameter), this);
                }
                if (index != IndexOf(value))
                {
                    throw ADP.ParametersIsParent(typeof(SqlParameter), this);
                }
            }

            string name = ((SqlParameter)value).ParameterName;
            if (name.Length == 0)
            {
                index = 1;
                do
                {
                    name = ADP.Parameter + index.ToString(CultureInfo.CurrentCulture);
                    index++;
                } while (-1 != IndexOf(name));
                ((SqlParameter)value).ParameterName = name;
            }
        }

        private void ValidateType(object value)
        {
            if (value is null)
            {
                throw ADP.ParameterNull(nameof(value), this, typeof(SqlParameter));
            }
            else if (!typeof(SqlParameter).IsInstanceOfType(value))
            {
                throw ADP.InvalidParameterType(this, typeof(SqlParameter), value);
            }
        }
    }
}
