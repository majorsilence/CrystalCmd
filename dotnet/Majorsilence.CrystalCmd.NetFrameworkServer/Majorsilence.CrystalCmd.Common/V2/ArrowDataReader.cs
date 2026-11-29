using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;

namespace Majorsilence.CrystalCmd.Common.V2
{
    /// <summary>
    /// Reads a table stored as one or more Apache Arrow IPC streams ("segments") as one
    /// forward-only <see cref="IDataReader"/>. Only the current record batch is in memory, so
    /// a table of any size can be read. Every segment must have the same columns.
    /// </summary>
    public sealed class ArrowDataReader : DbDataReader
    {
        private const int FileBuffer = 1024 * 1024;

        private readonly IEnumerator<Func<Stream>> _segments;
        private readonly Column[] _columns;
        private readonly Dictionary<string, int> _ordinals;
        private Stream _stream;
        private ArrowStreamReader _reader;
        private RecordBatch _batch;
        private Func<int, object>[] _accessors;
        private int _row = -1;
        private int _segmentIndex;
        private bool _closed;

        private sealed class Column
        {
            public string Name;
            public Type Type;
            public Field Field;
        }

        /// <summary>Reads the segments in order; each function opens one.</summary>
        public ArrowDataReader(IEnumerable<Func<Stream>> segments)
        {
            if (segments == null) throw new ArgumentNullException(nameof(segments));
            _segments = segments.GetEnumerator();
            if (!OpenNextSegment())
                throw new ArgumentException("A table needs at least one Arrow segment.", nameof(segments));

            var schema = _reader.Schema
                         ?? throw new InvalidDataException("The table is not an Arrow IPC stream with a schema. Send the Arrow stream format (not the file format), starting with its schema.");
            ArrowTypeMap.EnsureSupported(schema);
            _columns = UniqueNames(schema.FieldsList.Select(f => f.Name))
                .Select((name, i) => new Column { Name = name, Field = schema.FieldsList[i], Type = ArrowTypeMap.FromArrow(schema.FieldsList[i].DataType) })
                .ToArray();
            _ordinals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _columns.Length; i++)
                if (!_ordinals.ContainsKey(_columns[i].Name)) _ordinals[_columns[i].Name] = i;
        }

        /// <summary>Reads one Arrow IPC stream.</summary>
        public ArrowDataReader(Stream stream, bool leaveOpen = false)
            : this(new Func<Stream>[] { () => leaveOpen ? new NonClosingStream(stream) : stream })
        {
        }

        /// <summary>Reads Arrow IPC stream files, in order, as one table.</summary>
        public static ArrowDataReader OpenFiles(IEnumerable<string> paths) =>
            new ArrowDataReader(paths.Select(p => (Func<Stream>)(() =>
                new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read, FileBuffer, FileOptions.SequentialScan))).ToList());

        /// <summary>The schema of a stream, read from its first message alone.</summary>
        public static Schema ReadSchema(Stream stream)
        {
            using (var reader = new ArrowStreamReader(stream, leaveOpen: true))
                return reader.Schema
                       ?? throw new InvalidDataException("The table is not an Arrow IPC stream with a schema. Send the Arrow stream format (not the file format), starting with its schema.");
        }

        // Duplicate names are legal in Arrow and not in a DataTable; the later ones get _1, _2.
        private static List<string> UniqueNames(IEnumerable<string> names)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var raw in names)
            {
                var name = string.IsNullOrEmpty(raw) ? "Column" : raw;
                var candidate = name;
                for (int n = 1; !seen.Add(candidate); n++) candidate = name + "_" + n.ToString(CultureInfo.InvariantCulture);
                result.Add(candidate);
            }
            return result;
        }

        private bool OpenNextSegment()
        {
            DisposeSegment();
            if (!_segments.MoveNext()) return false;
            _stream = _segments.Current();
            _reader = new ArrowStreamReader(_stream);
            if (_columns != null) EnsureSameColumns(_reader.Schema);
            _segmentIndex++;
            return true;
        }

        private void EnsureSameColumns(Schema schema)
        {
            var fields = schema.FieldsList;
            bool same = fields.Count == _columns.Length
                        && fields.Select((f, i) => f.Name == _columns[i].Field.Name && ArrowTypeMap.FromArrow(f.DataType) == _columns[i].Type).All(x => x);
            if (!same)
                throw new InvalidDataException(
                    $"Segment {_segmentIndex + 1} of the table has different columns from the first segment. Every segment must have the same columns, in the same order, of the same types.");
        }

        private void DisposeSegment()
        {
            _batch?.Dispose();
            _batch = null;
            _reader?.Dispose();
            _reader = null;
            _stream?.Dispose();
            _stream = null;
        }

        public override bool Read()
        {
            if (_closed) return false;
            _row++;
            while (_batch == null || _row >= _batch.Length)
            {
                _batch?.Dispose();
                _batch = _reader?.ReadNextRecordBatch();
                if (_batch == null)
                {
                    if (!OpenNextSegment())
                    {
                        Close();
                        return false;
                    }
                    continue;
                }
                _row = 0;
                _accessors = new Func<int, object>[_columns.Length];
                for (int i = 0; i < _columns.Length; i++)
                    _accessors[i] = Accessor(_batch.Column(i), _columns[i].Field.DataType);
            }
            return true;
        }

        // ---------------------------------------------------------------- values

        private static Func<int, object> Accessor(IArrowArray array, IArrowType type)
        {
            switch (array)
            {
                case StringArray a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetString(i);
                case LargeStringArray a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetString(i);
                case BooleanArray a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetValue(i).Value;
                case Int8Array a: return Primitive(a);
                case UInt8Array a: return Primitive(a);
                case Int16Array a: return Primitive(a);
                case UInt16Array a: return Primitive(a);
                case Int32Array a: return Primitive(a);
                case UInt32Array a: return Primitive(a);
                case Int64Array a: return Primitive(a);
                case UInt64Array a: return Primitive(a);
                case FloatArray a: return Primitive(a);
                case DoubleArray a: return Primitive(a);
                case Decimal128Array a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetValue(i).Value;
                case Decimal256Array a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetValue(i).Value;
                case TimestampArray a:
                {
                    bool zoned = !string.IsNullOrEmpty(((TimestampType)a.Data.DataType).Timezone);
                    return i =>
                    {
                        if (a.IsNull(i)) return DBNull.Value;
                        var value = a.GetTimestamp(i).Value;
                        // A zoned timestamp is an instant, read as UTC; a naive one is wall-clock time.
                        return zoned ? value.UtcDateTime : DateTime.SpecifyKind(value.DateTime, DateTimeKind.Unspecified);
                    };
                }
                case Date32Array a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetDateTime(i).Value;
                case Date64Array a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetDateTime(i).Value;
                case Time32Array a:
                {
                    var unit = ((Time32Type)a.Data.DataType).Unit;
                    return i => a.IsNull(i) ? DBNull.Value : (object)ToTimeSpan(a.GetValue(i).Value, unit);
                }
                case Time64Array a:
                {
                    var unit = ((Time64Type)a.Data.DataType).Unit;
                    return i => a.IsNull(i) ? DBNull.Value : (object)ToTimeSpan(a.GetValue(i).Value, unit);
                }
                case Apache.Arrow.Arrays.FixedSizeBinaryArray a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetBytes(i).ToArray();
                case LargeBinaryArray a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetBytes(i).ToArray();
                case BinaryArray a: return i => a.IsNull(i) ? DBNull.Value : (object)a.GetBytes(i).ToArray();
                case DictionaryArray a:
                {
                    var values = Accessor(a.Dictionary, ((DictionaryType)type).ValueType);
                    var indices = Accessor(a.Indices, ((DictionaryType)type).IndexType);
                    return i =>
                    {
                        var index = indices(i);
                        return index is DBNull ? DBNull.Value : values(Convert.ToInt32(index, CultureInfo.InvariantCulture));
                    };
                }
                case NullArray _: return _ => DBNull.Value;
                default:
                    throw new NotSupportedException($"Arrow array type {array.GetType().Name} cannot be bound by a report.");
            }
        }

        private static Func<int, object> Primitive<T>(PrimitiveArray<T> a) where T : struct, IEquatable<T> =>
            i => a.IsNull(i) ? DBNull.Value : (object)a.GetValue(i).Value;

        private static TimeSpan ToTimeSpan(long value, TimeUnit unit)
        {
            switch (unit)
            {
                case TimeUnit.Second: return TimeSpan.FromTicks(value * TimeSpan.TicksPerSecond);
                case TimeUnit.Millisecond: return TimeSpan.FromTicks(value * TimeSpan.TicksPerMillisecond);
                case TimeUnit.Microsecond: return TimeSpan.FromTicks(value * 10);
                default: return TimeSpan.FromTicks(value / 100);
            }
        }

        private object Current(int ordinal)
        {
            if (_batch == null || _row < 0) throw new InvalidOperationException("Call Read before reading values.");
            return _accessors[ordinal](_row);
        }

        public override object GetValue(int ordinal) => Current(ordinal);

        public override int GetValues(object[] values)
        {
            int n = Math.Min(values.Length, _columns.Length);
            for (int i = 0; i < n; i++) values[i] = Current(i);
            return n;
        }

        public override bool IsDBNull(int ordinal) => Current(ordinal) is DBNull;

        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));

        public override bool GetBoolean(int ordinal) => (bool)Current(ordinal);
        public override byte GetByte(int ordinal) => Convert.ToByte(Current(ordinal), CultureInfo.InvariantCulture);
        public override char GetChar(int ordinal) => Convert.ToChar(Current(ordinal), CultureInfo.InvariantCulture);
        public override DateTime GetDateTime(int ordinal) => (DateTime)Current(ordinal);
        public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(Current(ordinal), CultureInfo.InvariantCulture);
        public override double GetDouble(int ordinal) => Convert.ToDouble(Current(ordinal), CultureInfo.InvariantCulture);
        public override float GetFloat(int ordinal) => Convert.ToSingle(Current(ordinal), CultureInfo.InvariantCulture);
        public override Guid GetGuid(int ordinal) => Current(ordinal) is Guid g ? g : Guid.Parse((string)Current(ordinal));
        public override short GetInt16(int ordinal) => Convert.ToInt16(Current(ordinal), CultureInfo.InvariantCulture);
        public override int GetInt32(int ordinal) => Convert.ToInt32(Current(ordinal), CultureInfo.InvariantCulture);
        public override long GetInt64(int ordinal) => Convert.ToInt64(Current(ordinal), CultureInfo.InvariantCulture);
        public override string GetString(int ordinal) => (string)Current(ordinal);

        public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length)
        {
            var bytes = (byte[])Current(ordinal);
            if (buffer == null) return bytes.Length;
            int count = (int)Math.Max(0, Math.Min(length, bytes.Length - dataOffset));
            System.Array.Copy(bytes, dataOffset, buffer, bufferOffset, count);
            return count;
        }

        public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length)
        {
            var s = (string)Current(ordinal);
            if (buffer == null) return s.Length;
            int count = (int)Math.Max(0, Math.Min(length, s.Length - dataOffset));
            s.CopyTo((int)dataOffset, buffer, bufferOffset, count);
            return count;
        }

        // ---------------------------------------------------------------- shape

        public override int FieldCount => _columns.Length;
        public override string GetName(int ordinal) => _columns[ordinal].Name;
        public override Type GetFieldType(int ordinal) => _columns[ordinal].Type;
        public override string GetDataTypeName(int ordinal) => _columns[ordinal].Type.Name;

        public override int GetOrdinal(string name) =>
            _ordinals.TryGetValue(name, out var i) ? i : throw new IndexOutOfRangeException($"No column named '{name}'.");

        public override DataTable GetSchemaTable()
        {
            var table = new DataTable("SchemaTable") { Locale = CultureInfo.InvariantCulture };
            table.Columns.Add(SchemaTableColumn.ColumnName, typeof(string));
            table.Columns.Add(SchemaTableColumn.ColumnOrdinal, typeof(int));
            table.Columns.Add(SchemaTableColumn.ColumnSize, typeof(int));
            table.Columns.Add(SchemaTableColumn.NumericPrecision, typeof(short));
            table.Columns.Add(SchemaTableColumn.NumericScale, typeof(short));
            table.Columns.Add(SchemaTableColumn.DataType, typeof(Type));
            table.Columns.Add(SchemaTableColumn.ProviderType, typeof(int));
            table.Columns.Add(SchemaTableColumn.IsLong, typeof(bool));
            table.Columns.Add(SchemaTableColumn.AllowDBNull, typeof(bool));
            table.Columns.Add(SchemaTableOptionalColumn.IsReadOnly, typeof(bool));
            table.Columns.Add(SchemaTableOptionalColumn.IsRowVersion, typeof(bool));
            table.Columns.Add(SchemaTableColumn.IsUnique, typeof(bool));
            table.Columns.Add(SchemaTableColumn.IsKey, typeof(bool));
            table.Columns.Add(SchemaTableOptionalColumn.IsAutoIncrement, typeof(bool));
            table.Columns.Add(SchemaTableColumn.BaseColumnName, typeof(string));
            table.Columns.Add(SchemaTableColumn.BaseSchemaName, typeof(string));
            table.Columns.Add(SchemaTableColumn.BaseTableName, typeof(string));
            for (int i = 0; i < _columns.Length; i++)
            {
                var c = _columns[i];
                var decimalType = c.Field.DataType as Decimal128Type;
                table.Rows.Add(c.Name, i, -1,
                    decimalType != null ? (short)decimalType.Precision : (object)DBNull.Value,
                    decimalType != null ? (short)decimalType.Scale : (object)DBNull.Value,
                    c.Type, (int)c.Field.DataType.TypeId,
                    c.Type == typeof(byte[]), c.Field.IsNullable, true, false, false, false, false,
                    c.Name, DBNull.Value, DBNull.Value);
            }
            return table;
        }

        public override bool HasRows => true;
        public override bool IsClosed => _closed;
        public override int RecordsAffected => -1;
        public override int Depth => 0;
        public override bool NextResult() => false;
        public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

        public override void Close()
        {
            if (_closed) return;
            _closed = true;
            DisposeSegment();
            _segments.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Close();
            base.Dispose(disposing);
        }

        private sealed class NonClosingStream : Stream
        {
            private readonly Stream _inner;
            public NonClosingStream(Stream inner) { _inner = inner; }
            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    /// <summary>Loads Arrow segments into a <see cref="DataTable"/>, for a backend that takes one.</summary>
    public static class ArrowTableLoader
    {
        public static DataTable Load(IEnumerable<string> segmentPaths, string tableName = null)
        {
            using (var reader = ArrowDataReader.OpenFiles(segmentPaths))
                return Load(reader, tableName);
        }

        public static DataTable Load(IDataReader reader, string tableName = null)
        {
            var table = new DataTable(tableName ?? string.Empty) { Locale = CultureInfo.InvariantCulture };
            for (int i = 0; i < reader.FieldCount; i++)
                table.Columns.Add(reader.GetName(i), reader.GetFieldType(i));

            table.BeginLoadData();
            var values = new object[reader.FieldCount];
            while (reader.Read())
            {
                reader.GetValues(values);
                table.Rows.Add(values);
            }
            table.EndLoadData();
            return table;
        }
    }
}
