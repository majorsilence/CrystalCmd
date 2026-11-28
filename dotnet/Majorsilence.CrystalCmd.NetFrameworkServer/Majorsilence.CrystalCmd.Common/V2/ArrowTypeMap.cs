using System;
using System.Linq;
using Apache.Arrow;
using Apache.Arrow.Types;

namespace Majorsilence.CrystalCmd.Common.V2
{
    /// <summary>
    /// Which Arrow type a .NET column is written as, and which .NET type an Arrow column is
    /// read back as. The round trip keeps the column types CrystalCmd's v1 CSV kept, so a
    /// report binds a v2 table the way it bound the same data sent as CSV.
    /// </summary>
    public static class ArrowTypeMap
    {
        /// <summary>Decimal columns: 38 digits with 10 after the point.</summary>
        public static readonly Decimal128Type DecimalType = new Decimal128Type(38, 10);

        /// <summary>The Arrow type a column of <paramref name="type"/> is written as.</summary>
        public static IArrowType ToArrow(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type == typeof(string) || type == typeof(char) || type == typeof(Guid)) return StringType.Default;
            if (type == typeof(bool)) return BooleanType.Default;
            if (type == typeof(sbyte)) return Int8Type.Default;
            if (type == typeof(byte)) return UInt8Type.Default;
            if (type == typeof(short)) return Int16Type.Default;
            if (type == typeof(ushort)) return UInt16Type.Default;
            if (type == typeof(int)) return Int32Type.Default;
            if (type == typeof(uint)) return UInt32Type.Default;
            if (type == typeof(long)) return Int64Type.Default;
            if (type == typeof(ulong)) return UInt64Type.Default;
            if (type == typeof(float)) return FloatType.Default;
            if (type == typeof(double)) return DoubleType.Default;
            if (type == typeof(decimal)) return DecimalType;
            // Wall-clock time, as a DataTable holds it: no zone.
            if (type == typeof(DateTime)) return new TimestampType(TimeUnit.Microsecond, (string)null);
            if (type == typeof(DateTimeOffset)) return new TimestampType(TimeUnit.Microsecond, "UTC");
            if (type == typeof(TimeSpan)) return new Time64Type(TimeUnit.Microsecond);
            if (type == typeof(byte[])) return BinaryType.Default;
            // Anything else travels as its invariant text, as v1's CSV carried it.
            return StringType.Default;
        }

        /// <summary>
        /// The .NET type an Arrow column is read as, or null when the type is not one a
        /// report can bind.
        /// </summary>
        public static Type FromArrow(IArrowType type)
        {
            switch (type.TypeId)
            {
                case ArrowTypeId.String:
                case ArrowTypeId.LargeString:
                case ArrowTypeId.Null:
                    return typeof(string);
                case ArrowTypeId.Boolean: return typeof(bool);
                case ArrowTypeId.Int8: return typeof(sbyte);
                case ArrowTypeId.UInt8: return typeof(byte);
                case ArrowTypeId.Int16: return typeof(short);
                case ArrowTypeId.UInt16: return typeof(ushort);
                case ArrowTypeId.Int32: return typeof(int);
                case ArrowTypeId.UInt32: return typeof(uint);
                case ArrowTypeId.Int64: return typeof(long);
                case ArrowTypeId.UInt64: return typeof(ulong);
                case ArrowTypeId.Float: return typeof(float);
                case ArrowTypeId.Double: return typeof(double);
                case ArrowTypeId.Decimal128:
                case ArrowTypeId.Decimal256: return typeof(decimal);
                case ArrowTypeId.Timestamp:
                case ArrowTypeId.Date32:
                case ArrowTypeId.Date64: return typeof(DateTime);
                case ArrowTypeId.Time32:
                case ArrowTypeId.Time64: return typeof(TimeSpan);
                case ArrowTypeId.Binary:
                case ArrowTypeId.LargeBinary:
                case ArrowTypeId.FixedSizedBinary: return typeof(byte[]);
                case ArrowTypeId.Dictionary: return FromArrow(((DictionaryType)type).ValueType);
                default: return null;
            }
        }

        /// <summary>
        /// Throws <see cref="NotSupportedException"/> naming every column whose type a report
        /// cannot bind, so a bad upload is refused when it arrives rather than when it renders.
        /// </summary>
        public static void EnsureSupported(Schema schema)
        {
            var bad = schema.FieldsList
                .Where(f => FromArrow(f.DataType) == null)
                .Select(f => $"'{f.Name}' ({f.DataType.Name})")
                .ToList();
            if (bad.Count > 0)
                throw new NotSupportedException(
                    "These columns have Arrow types a report cannot bind: " + string.Join(", ", bad)
                    + ". Use strings, booleans, integers, floating point, decimals, timestamps, dates, times or binary.");
        }
    }
}
