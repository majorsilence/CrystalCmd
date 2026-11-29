using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;

namespace Majorsilence.CrystalCmd.Common.V2
{
    public sealed class ArrowWriteOptions
    {
        /// <summary>A record batch is closed at this many rows…</summary>
        public int BatchRows { get; set; } = 65_536;

        /// <summary>…or when its values reach about this many bytes, whichever is first.</summary>
        public long BatchBytes { get; set; } = 32L * 1024 * 1024;
    }

    /// <summary>
    /// Writes a table as an Apache Arrow IPC stream, one record batch at a time, so only one
    /// batch is in memory whatever the table's size. Accepts an <see cref="IDataReader"/>
    /// (a database query streams straight through), a <see cref="DataTable"/>, or objects.
    /// </summary>
    public static class ArrowTableWriter
    {
        public static Task<long> WriteAsync(DataTable table, Stream output, ArrowWriteOptions options = null,
            CancellationToken cancellationToken = default)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            using (var reader = table.CreateDataReader())
                return WriteAsync(reader, output, options, cancellationToken);
        }

        public static async Task<long> WriteAsync<T>(IEnumerable<T> items, Stream output, ArrowWriteOptions options = null,
            CancellationToken cancellationToken = default)
        {
            using (var reader = new ObjectDataReader<T>(items))
                return await WriteAsync(reader, output, options, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Writes every row of <paramref name="reader"/>; returns the row count.</summary>
        public static async Task<long> WriteAsync(IDataReader reader, Stream output, ArrowWriteOptions options = null,
            CancellationToken cancellationToken = default)
        {
            long rows = 0;
            var batches = new BatchSource(reader, options ?? new ArrowWriteOptions());
            using (var writer = new ArrowStreamWriter(output, batches.Schema, leaveOpen: true))
            {
                await writer.WriteStartAsync(cancellationToken).ConfigureAwait(false);
                RecordBatch batch;
                while ((batch = batches.Next(cancellationToken)) != null)
                {
                    using (batch)
                    {
                        await writer.WriteRecordBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                        rows += batch.Length;
                    }
                }
                await writer.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            }
            return rows;
        }

        /// <summary>
        /// Writes the rows as a series of Arrow streams of about <paramref name="segmentBytes"/>
        /// each, every one complete in itself (schema, batches, end marker). Each segment is
        /// written to a stream from <paramref name="openSegment"/> and handed to
        /// <paramref name="segmentWritten"/> once complete, so it can be uploaded and retried
        /// on its own. A table with no rows is one segment holding only its schema.
        /// </summary>
        public static async Task<long> WriteSegmentsAsync(IDataReader reader, long segmentBytes,
            Func<int, Stream> openSegment, Func<int, Stream, Task> segmentWritten,
            ArrowWriteOptions options = null, CancellationToken cancellationToken = default)
        {
            if (segmentBytes <= 0) throw new ArgumentOutOfRangeException(nameof(segmentBytes));
            var batches = new BatchSource(reader, options ?? new ArrowWriteOptions());
            long rows = 0;
            int segment = 0;
            Stream stream = null;
            ArrowStreamWriter writer = null;
            long start = 0;

            async Task Finish()
            {
                await writer.WriteEndAsync(cancellationToken).ConfigureAwait(false);
                writer.Dispose();
                writer = null;
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                var done = stream;
                stream = null;
                await segmentWritten(segment, done).ConfigureAwait(false);
                segment++;
            }

            try
            {
                RecordBatch batch;
                while ((batch = batches.Next(cancellationToken)) != null)
                {
                    using (batch)
                    {
                        if (writer == null)
                        {
                            stream = openSegment(segment);
                            start = stream.CanSeek ? stream.Position : 0;
                            writer = new ArrowStreamWriter(stream, batches.Schema, leaveOpen: true);
                            await writer.WriteStartAsync(cancellationToken).ConfigureAwait(false);
                        }
                        await writer.WriteRecordBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                        rows += batch.Length;
                    }
                    long written = stream.CanSeek ? stream.Position - start : batches.BytesProduced;
                    if (written >= segmentBytes)
                    {
                        await Finish().ConfigureAwait(false);
                        batches.ResetBytes();
                    }
                }

                if (writer == null && segment == 0)
                {
                    // No rows at all: one segment that carries the columns.
                    stream = openSegment(0);
                    writer = new ArrowStreamWriter(stream, batches.Schema, leaveOpen: true);
                    await writer.WriteStartAsync(cancellationToken).ConfigureAwait(false);
                }
                if (writer != null)
                    await Finish().ConfigureAwait(false);
            }
            finally
            {
                writer?.Dispose();
                stream?.Dispose();
            }
            return rows;
        }

        /// <summary>The Arrow schema a reader's columns are written with.</summary>
        public static Schema SchemaOf(IDataReader reader)
        {
            var builder = new Schema.Builder();
            for (int i = 0; i < reader.FieldCount; i++)
                builder.Field(new Field(reader.GetName(i), ArrowTypeMap.ToArrow(reader.GetFieldType(i)), nullable: true));
            return builder.Build();
        }

        // ---------------------------------------------------------------- batching

        private sealed class BatchSource
        {
            private readonly IDataReader _reader;
            private readonly ArrowWriteOptions _options;
            private readonly object[] _values;
            private bool _done;

            public BatchSource(IDataReader reader, ArrowWriteOptions options)
            {
                _reader = reader ?? throw new ArgumentNullException(nameof(reader));
                _options = options;
                if (options.BatchRows <= 0) throw new ArgumentOutOfRangeException(nameof(options), "BatchRows must be positive.");
                Schema = SchemaOf(reader);
                _values = new object[reader.FieldCount];
            }

            public Schema Schema { get; }

            /// <summary>Approximate bytes of values produced since the last reset.</summary>
            public long BytesProduced { get; private set; }

            public void ResetBytes() => BytesProduced = 0;

            public RecordBatch Next(CancellationToken ct)
            {
                if (_done) return null;
                var columns = Schema.FieldsList.Select(f => ColumnBuilder.For(f.DataType)).ToArray();
                int rows = 0;
                long bytes = 0;
                while (rows < _options.BatchRows && bytes < _options.BatchBytes)
                {
                    if (!_reader.Read())
                    {
                        _done = true;
                        break;
                    }
                    if ((rows & 1023) == 0) ct.ThrowIfCancellationRequested();
                    _reader.GetValues(_values);
                    for (int i = 0; i < columns.Length; i++)
                    {
                        var v = _values[i];
                        if (v == null || v is DBNull) columns[i].AppendNull();
                        else bytes += columns[i].Append(v);
                    }
                    rows++;
                }
                if (rows == 0) return null;
                BytesProduced += bytes;
                return new RecordBatch(Schema, columns.Select(c => c.Build()), rows);
            }
        }

        private abstract class ColumnBuilder
        {
            public abstract long Append(object value);
            public abstract void AppendNull();
            public abstract IArrowArray Build();

            public static ColumnBuilder For(IArrowType type)
            {
                switch (type.TypeId)
                {
                    case ArrowTypeId.String: return new StringColumn();
                    case ArrowTypeId.Boolean: return new Of<BooleanArray.Builder>(new BooleanArray.Builder(), (b, v) => { b.Append(Convert.ToBoolean(v, CultureInfo.InvariantCulture)); return 1; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.Int8: return new Of<Int8Array.Builder>(new Int8Array.Builder(), (b, v) => { b.Append(Convert.ToSByte(v, CultureInfo.InvariantCulture)); return 1; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.UInt8: return new Of<UInt8Array.Builder>(new UInt8Array.Builder(), (b, v) => { b.Append(Convert.ToByte(v, CultureInfo.InvariantCulture)); return 1; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.Int16: return new Of<Int16Array.Builder>(new Int16Array.Builder(), (b, v) => { b.Append(Convert.ToInt16(v, CultureInfo.InvariantCulture)); return 2; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.UInt16: return new Of<UInt16Array.Builder>(new UInt16Array.Builder(), (b, v) => { b.Append(Convert.ToUInt16(v, CultureInfo.InvariantCulture)); return 2; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.Int32: return new Of<Int32Array.Builder>(new Int32Array.Builder(), (b, v) => { b.Append(Convert.ToInt32(v, CultureInfo.InvariantCulture)); return 4; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.UInt32: return new Of<UInt32Array.Builder>(new UInt32Array.Builder(), (b, v) => { b.Append(Convert.ToUInt32(v, CultureInfo.InvariantCulture)); return 4; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.Int64: return new Of<Int64Array.Builder>(new Int64Array.Builder(), (b, v) => { b.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture)); return 8; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.UInt64: return new Of<UInt64Array.Builder>(new UInt64Array.Builder(), (b, v) => { b.Append(Convert.ToUInt64(v, CultureInfo.InvariantCulture)); return 8; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.Float: return new Of<FloatArray.Builder>(new FloatArray.Builder(), (b, v) => { b.Append(Convert.ToSingle(v, CultureInfo.InvariantCulture)); return 4; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.Double: return new Of<DoubleArray.Builder>(new DoubleArray.Builder(), (b, v) => { b.Append(Convert.ToDouble(v, CultureInfo.InvariantCulture)); return 8; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.Decimal128: return new Of<Decimal128Array.Builder>(new Decimal128Array.Builder((Decimal128Type)type), (b, v) => { b.Append(Convert.ToDecimal(v, CultureInfo.InvariantCulture)); return 16; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.Timestamp: return new TimestampColumn((TimestampType)type);
                    case ArrowTypeId.Time64: return new Of<Time64Array.Builder>(new Time64Array.Builder((Time64Type)type), (b, v) => { b.Append(((TimeSpan)v).Ticks / 10); return 8; }, b => b.AppendNull(), b => b.Build());
                    case ArrowTypeId.Binary: return new Of<BinaryArray.Builder>(new BinaryArray.Builder(), (b, v) => { var bytes = (byte[])v; b.Append((ReadOnlySpan<byte>)bytes); return bytes.Length; }, b => b.AppendNull(), b => b.Build());
                    default: throw new NotSupportedException($"No writer for Arrow type {type.Name}.");
                }
            }

            private sealed class Of<TBuilder> : ColumnBuilder
            {
                private readonly TBuilder _builder;
                private readonly Func<TBuilder, object, long> _append;
                private readonly Action<TBuilder> _appendNull;
                private readonly Func<TBuilder, IArrowArray> _build;

                public Of(TBuilder builder, Func<TBuilder, object, long> append, Action<TBuilder> appendNull, Func<TBuilder, IArrowArray> build)
                {
                    _builder = builder; _append = append; _appendNull = appendNull; _build = build;
                }

                public override long Append(object value) => _append(_builder, value);
                public override void AppendNull() => _appendNull(_builder);
                public override IArrowArray Build() => _build(_builder);
            }

            private sealed class StringColumn : ColumnBuilder
            {
                private readonly StringArray.Builder _builder = new StringArray.Builder();

                public override long Append(object value)
                {
                    string s = value as string
                               ?? (value is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : value.ToString());
                    _builder.Append(s);
                    return s.Length + 4;
                }

                public override void AppendNull() => _builder.AppendNull();
                public override IArrowArray Build() => _builder.Build();
            }

            private sealed class TimestampColumn : ColumnBuilder
            {
                private readonly TimestampArray.Builder _builder;

                public TimestampColumn(TimestampType type) { _builder = new TimestampArray.Builder(type); }

                public override long Append(object value)
                {
                    DateTimeOffset instant;
                    if (value is DateTimeOffset dto) instant = dto.ToUniversalTime();
                    else
                    {
                        var dt = Convert.ToDateTime(value, CultureInfo.InvariantCulture);
                        // Wall-clock time is stored as written, whatever its Kind says.
                        instant = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), TimeSpan.Zero);
                    }
                    _builder.Append(instant);
                    return 8;
                }

                public override void AppendNull() => _builder.AppendNull();
                public override IArrowArray Build() => _builder.Build();
            }
        }
    }

    /// <summary>The public readable properties of <typeparamref name="T"/> as the columns of a reader.</summary>
    internal sealed class ObjectDataReader<T> : DataTableReaderAdapter
    {
        private readonly IEnumerator<T> _items;
        private readonly PropertyInfo[] _properties;
        private T _current;

        public ObjectDataReader(IEnumerable<T> items)
        {
            if (items == null) throw new ArgumentNullException(nameof(items));
            _items = items.GetEnumerator();
            _properties = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0).ToArray();
        }

        public override int FieldCount => _properties.Length;
        public override string GetName(int i) => _properties[i].Name;
        public override Type GetFieldType(int i) => Nullable.GetUnderlyingType(_properties[i].PropertyType) ?? _properties[i].PropertyType;
        public override object GetValue(int i) => _properties[i].GetValue(_current, null) ?? DBNull.Value;
        public override bool Read()
        {
            if (!_items.MoveNext()) return false;
            _current = _items.Current;
            return true;
        }
        public override void Dispose() => _items.Dispose();
    }

    /// <summary>The members of <see cref="IDataReader"/> a simple row source does not need.</summary>
    internal abstract class DataTableReaderAdapter : IDataReader
    {
        public abstract int FieldCount { get; }
        public abstract string GetName(int i);
        public abstract Type GetFieldType(int i);
        public abstract object GetValue(int i);
        public abstract bool Read();
        public abstract void Dispose();

        public int GetValues(object[] values)
        {
            int n = Math.Min(values.Length, FieldCount);
            for (int i = 0; i < n; i++) values[i] = GetValue(i);
            return n;
        }

        public object this[int i] => GetValue(i);
        public object this[string name] => GetValue(GetOrdinal(name));
        public int GetOrdinal(string name)
        {
            for (int i = 0; i < FieldCount; i++)
                if (string.Equals(GetName(i), name, StringComparison.OrdinalIgnoreCase)) return i;
            throw new IndexOutOfRangeException(name);
        }
        public bool IsDBNull(int i) => GetValue(i) is DBNull;
        public string GetDataTypeName(int i) => GetFieldType(i).Name;
        public bool GetBoolean(int i) => (bool)GetValue(i);
        public byte GetByte(int i) => (byte)GetValue(i);
        public long GetBytes(int i, long fieldOffset, byte[] buffer, int bufferoffset, int length) => throw new NotSupportedException();
        public char GetChar(int i) => (char)GetValue(i);
        public long GetChars(int i, long fieldoffset, char[] buffer, int bufferoffset, int length) => throw new NotSupportedException();
        public IDataReader GetData(int i) => throw new NotSupportedException();
        public DateTime GetDateTime(int i) => (DateTime)GetValue(i);
        public decimal GetDecimal(int i) => (decimal)GetValue(i);
        public double GetDouble(int i) => (double)GetValue(i);
        public float GetFloat(int i) => (float)GetValue(i);
        public Guid GetGuid(int i) => (Guid)GetValue(i);
        public short GetInt16(int i) => (short)GetValue(i);
        public int GetInt32(int i) => (int)GetValue(i);
        public long GetInt64(int i) => (long)GetValue(i);
        public string GetString(int i) => (string)GetValue(i);
        public void Close() => Dispose();
        public DataTable GetSchemaTable() => null;
        public bool NextResult() => false;
        public int Depth => 0;
        public bool IsClosed => false;
        public int RecordsAffected => -1;
    }
}
