using System.Data;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Majorsilence.CrystalCmd.Common.V2;

namespace Majorsilence.CrystalCmd.V2.Tests.Arrow;

/// <summary>
/// A table written by <see cref="ArrowTableWriter"/> and read back by
/// <see cref="ArrowDataReader"/> keeps its columns, types, values and nulls: what a report
/// bound from v1's CSV it binds from v2's Arrow.
/// </summary>
[TestFixture]
public class ArrowRoundTripTests
{
    private static DataTable EveryType()
    {
        var dt = new DataTable();
        dt.Columns.Add("Text", typeof(string));
        dt.Columns.Add("Flag", typeof(bool));
        dt.Columns.Add("SByte", typeof(sbyte));
        dt.Columns.Add("Byte", typeof(byte));
        dt.Columns.Add("Short", typeof(short));
        dt.Columns.Add("UShort", typeof(ushort));
        dt.Columns.Add("Int", typeof(int));
        dt.Columns.Add("UInt", typeof(uint));
        dt.Columns.Add("Long", typeof(long));
        dt.Columns.Add("ULong", typeof(ulong));
        dt.Columns.Add("Float", typeof(float));
        dt.Columns.Add("Double", typeof(double));
        dt.Columns.Add("Decimal", typeof(decimal));
        dt.Columns.Add("When", typeof(DateTime));
        dt.Columns.Add("Duration", typeof(TimeSpan));
        dt.Columns.Add("Blob", typeof(byte[]));

        dt.Rows.Add("héllo, \"world\"\nnew line", true, (sbyte)-5, (byte)250, (short)-300, (ushort)60000, -2_000_000_000, 4_000_000_000u,
            long.MinValue, ulong.MaxValue, 1.5f, Math.PI, 12345678901234567.0123456789m,
            new DateTime(2026, 11, 28, 13, 45, 6, 789, DateTimeKind.Local), TimeSpan.FromHours(25.5), new byte[] { 0, 1, 2, 255 });
        dt.Rows.Add(DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value,
            DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
        dt.Rows.Add("", false, (sbyte)0, (byte)0, (short)0, (ushort)0, 0, 0u, 0L, 0ul, 0f, 0d, -0.0000000001m,
            new DateTime(1900, 1, 1), TimeSpan.Zero, System.Array.Empty<byte>());
        return dt;
    }

    private static async Task<DataTable> RoundTrip(DataTable table, ArrowWriteOptions? options = null)
    {
        using var ms = new MemoryStream();
        await ArrowTableWriter.WriteAsync(table, ms, options);
        ms.Position = 0;
        using var reader = new ArrowDataReader(ms);
        return ArrowTableLoader.Load(reader);
    }

    [Test]
    public async Task EveryType_KeepsItsColumnTypeAndValues()
    {
        var source = EveryType();
        var back = await RoundTrip(source);

        Assert.That(back.Columns.Cast<DataColumn>().Select(c => (c.ColumnName, c.DataType)),
            Is.EqualTo(source.Columns.Cast<DataColumn>().Select(c => (c.ColumnName, c.DataType))));
        Assert.That(back.Rows, Has.Count.EqualTo(3));
        for (int r = 0; r < source.Rows.Count; r++)
            for (int c = 0; c < source.Columns.Count; c++)
            {
                var expected = source.Rows[r][c];
                var actual = back.Rows[r][c];
                if (expected is DateTime e)
                    Assert.That(((DateTime)actual).Ticks, Is.EqualTo(e.Ticks), $"row {r} {source.Columns[c].ColumnName}: wall-clock time is kept as written");
                else
                    Assert.That(actual, Is.EqualTo(expected), $"row {r} {source.Columns[c].ColumnName}");
            }
    }

    [Test]
    public async Task ManyRows_AcrossManyBatches_AllArrive_InOrder()
    {
        var dt = new DataTable();
        dt.Columns.Add("Id", typeof(int));
        dt.Columns.Add("Name", typeof(string));
        for (int i = 0; i < 25_000; i++) dt.Rows.Add(i, "name " + i);

        var back = await RoundTrip(dt, new ArrowWriteOptions { BatchRows = 1_000 });

        Assert.That(back.Rows, Has.Count.EqualTo(25_000));
        Assert.That(back.Rows[24_999]["Name"], Is.EqualTo("name 24999"));
        Assert.That(Enumerable.Range(0, back.Rows.Count).All(i => (int)back.Rows[i]["Id"] == i));
    }

    [Test]
    public async Task Batches_CloseOnTheirByteBudget_AsWellAsTheirRowCount()
    {
        var dt = new DataTable();
        dt.Columns.Add("Big", typeof(string));
        var payload = new string('x', 100_000);
        for (int i = 0; i < 50; i++) dt.Rows.Add(payload);

        using var ms = new MemoryStream();
        await ArrowTableWriter.WriteAsync(dt, ms, new ArrowWriteOptions { BatchRows = 1_000_000, BatchBytes = 1_000_000 });
        ms.Position = 0;
        using var reader = new ArrowStreamReader(ms);
        int batches = 0;
        while (reader.ReadNextRecordBatch() is { } b) { batches++; b.Dispose(); }
        Assert.That(batches, Is.GreaterThanOrEqualTo(5), "about ten rows per 1 MB batch");
    }

    [Test]
    public async Task Segments_AreEachACompleteStream_AndReadBackAsOneTable()
    {
        var dt = new DataTable();
        dt.Columns.Add("Id", typeof(int));
        dt.Columns.Add("Pad", typeof(string));
        for (int i = 0; i < 10_000; i++) dt.Rows.Add(i, new string('p', 100));

        var segments = new List<byte[]>();
        using (var reader = dt.CreateDataReader())
        {
            await ArrowTableWriter.WriteSegmentsAsync(reader, segmentBytes: 200_000,
                openSegment: _ => new MemoryStream(),
                segmentWritten: (_, s) => { segments.Add(((MemoryStream)s).ToArray()); return Task.CompletedTask; },
                options: new ArrowWriteOptions { BatchRows = 500 });
        }

        Assert.That(segments, Has.Count.GreaterThan(3));
        foreach (var segment in segments)
            Assert.That(ArrowDataReader.ReadSchema(new MemoryStream(segment)).FieldsList.Select(f => f.Name), Is.EqualTo(new[] { "Id", "Pad" }),
                "each segment carries the schema");

        using var all = new ArrowDataReader(segments.Select(bytes => (Func<Stream>)(() => new MemoryStream(bytes))));
        var back = ArrowTableLoader.Load(all);
        Assert.That(back.Rows, Has.Count.EqualTo(10_000));
        Assert.That(Enumerable.Range(0, back.Rows.Count).All(i => (int)back.Rows[i]["Id"] == i));
    }

    [Test]
    public async Task AnEmptyTable_IsOneSegment_WithItsColumns()
    {
        var dt = new DataTable();
        dt.Columns.Add("Id", typeof(int));
        var segments = new List<byte[]>();
        using (var reader = dt.CreateDataReader())
            await ArrowTableWriter.WriteSegmentsAsync(reader, 1_000_000, _ => new MemoryStream(),
                (_, s) => { segments.Add(((MemoryStream)s).ToArray()); return Task.CompletedTask; });

        Assert.That(segments, Has.Count.EqualTo(1));
        using var back = new ArrowDataReader(new MemoryStream(segments[0]));
        Assert.That(back.FieldCount, Is.EqualTo(1));
        Assert.That(back.GetFieldType(0), Is.EqualTo(typeof(int)));
        Assert.That(back.Read(), Is.False);
    }

    [Test]
    public void SegmentsWithDifferentColumns_AreRefused()
    {
        static byte[] Write(params (string Name, Type Type)[] columns)
        {
            var dt = new DataTable();
            foreach (var (n, t) in columns) dt.Columns.Add(n, t);
            using var ms = new MemoryStream();
            ArrowTableWriter.WriteAsync(dt, ms).GetAwaiter().GetResult();
            return ms.ToArray();
        }
        var a = Write(("Id", typeof(int)));
        var b = Write(("Id", typeof(string)));
        using var reader = new ArrowDataReader(new Func<Stream>[] { () => new MemoryStream(a), () => new MemoryStream(b) });
        Assert.Throws<InvalidDataException>(() => { while (reader.Read()) { } });
    }

    [Test]
    public async Task Objects_AreWrittenByTheirPublicProperties()
    {
        var people = new[] { new Person { Name = "Ann", Age = 30, Born = new DateTime(1996, 5, 1) }, new Person { Name = "Bo", Age = null } };
        using var ms = new MemoryStream();
        await ArrowTableWriter.WriteAsync(people, ms);
        ms.Position = 0;
        var back = ArrowTableLoader.Load(new ArrowDataReader(ms));

        Assert.That(back.Columns.Cast<DataColumn>().Select(c => (c.ColumnName, c.DataType)),
            Is.EqualTo(new[] { ("Name", typeof(string)), ("Age", typeof(int)), ("Born", typeof(DateTime)) }));
        Assert.That(back.Rows[1]["Age"], Is.EqualTo(DBNull.Value));
        Assert.That(back.Rows[0]["Born"], Is.EqualTo(new DateTime(1996, 5, 1)));
    }

    public sealed class Person
    {
        public string Name { get; set; } = "";
        public int? Age { get; set; }
        public DateTime? Born { get; set; }
    }

    [Test]
    public void ArrowFromOtherProducers_DictionaryStringsZonedTimestampsAndDates_AreRead()
    {
        // The shapes pyarrow and pandas commonly send: categorical (dictionary) strings,
        // UTC timestamps, date32 and time-of-day columns, and duplicate column names.
        var dictType = new DictionaryType(Int32Type.Default, StringType.Default, false);
        var schema = new Schema.Builder()
            .Field(f => f.Name("Region").DataType(dictType).Nullable(true))
            .Field(f => f.Name("At").DataType(new TimestampType(TimeUnit.Millisecond, "UTC")).Nullable(true))
            .Field(f => f.Name("Day").DataType(Date32Type.Default).Nullable(true))
            .Field(f => f.Name("Day").DataType(Int64Type.Default).Nullable(true))
            .Build();
        var dictionary = new StringArray.Builder().Append("North").Append("South").Build();
        var indices = new Int32Array.Builder().Append(1).AppendNull().Append(0).Build();
        var at = new TimestampArray.Builder(new TimestampType(TimeUnit.Millisecond, "UTC"))
            .Append(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(-5))).AppendNull().AppendNull().Build();
        var day = new Date32Array.Builder().Append(new DateTime(2026, 2, 3)).AppendNull().AppendNull().Build();
        var n = new Int64Array.Builder().Append(1).Append(2).Append(3).Build();
        var batch = new RecordBatch(schema, new IArrowArray[] { new DictionaryArray(dictType, indices, dictionary), at, day, n }, 3);

        using var ms = new MemoryStream();
        using (var writer = new ArrowStreamWriter(ms, schema, leaveOpen: true))
        {
            writer.WriteRecordBatch(batch);
            writer.WriteEnd();
        }
        ms.Position = 0;
        var back = ArrowTableLoader.Load(new ArrowDataReader(ms));

        Assert.That(back.Columns.Cast<DataColumn>().Select(c => c.ColumnName), Is.EqualTo(new[] { "Region", "At", "Day", "Day_1" }));
        Assert.That(back.Rows[0]["Region"], Is.EqualTo("South"));
        Assert.That(back.Rows[1]["Region"], Is.EqualTo(DBNull.Value));
        Assert.That(back.Rows[2]["Region"], Is.EqualTo("North"));
        Assert.That(back.Rows[0]["At"], Is.EqualTo(new DateTime(2026, 1, 2, 8, 4, 5, DateTimeKind.Utc)));
        Assert.That(back.Rows[0]["Day"], Is.EqualTo(new DateTime(2026, 2, 3)));
    }

    [Test]
    public void AColumnOfAnUnbindableType_IsRefused_NamingIt()
    {
        var listType = new ListType(Int32Type.Default);
        var schema = new Schema.Builder().Field(f => f.Name("Tags").DataType(listType)).Build();
        using var ms = new MemoryStream();
        using (var writer = new ArrowStreamWriter(ms, schema, leaveOpen: true))
        {
            writer.WriteStart();
            writer.WriteEnd();
        }
        ms.Position = 0;
        var ex = Assert.Throws<NotSupportedException>(() => new ArrowDataReader(ms));
        Assert.That(ex!.Message, Does.Contain("'Tags'"));
    }

    [Test]
    public void AStreamWithNoSchema_IsRefusedWithAMessageThatSaysSo()
    {
        var ex = Assert.Throws<InvalidDataException>(() => new ArrowDataReader(new MemoryStream(new byte[] { 255, 255, 255, 255, 0, 0, 0, 0 })));
        Assert.That(ex!.Message, Does.Contain("stream format"));
    }

    [Test]
    public void TheReader_DescribesItsColumns_ForCallersThatAskTheSchemaTable()
    {
        using var ms = new MemoryStream();
        ArrowTableWriter.WriteAsync(EveryType(), ms).GetAwaiter().GetResult();
        ms.Position = 0;
        using var reader = new ArrowDataReader(ms);
        var schema = reader.GetSchemaTable();
        Assert.That(schema.Rows, Has.Count.EqualTo(16));
        Assert.That(schema.Rows[12]["DataType"], Is.EqualTo(typeof(decimal)));
        // DataTable.Load is what many consumers (the Crystal runtime among them) do with a reader.
        var loaded = new DataTable();
        loaded.Load(reader);
        Assert.That(loaded.Rows, Has.Count.EqualTo(3));
    }
}
