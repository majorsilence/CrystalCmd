using System.Data;
using Majorsilence.Crystal.RptEngine;
using Majorsilence.Crystal.Runtime;
using Majorsilence.CrystalCmd.Common;

namespace Majorsilence.CrystalCmd.RptEngine.Tests;

/// <summary>
/// The request contract read the way the Crystal worker's callers rely on, one rule per
/// test, without any template or engine involved.
/// </summary>
[TestFixture]
public class RequestTranslatorTests
{
    private static ReportAnalysis Analysis(params (string Table, string[] Columns)[] tables) => new()
    {
        Parameters = [],
        ParametersExtended = new Dictionary<string, string>(),
        DataTables = tables.Select(t => new DataTableAnalysis { TableName = t.Table, ColumnNames = t.Columns }).ToList(),
        TableLinks = [],
        Subreports = [],
        ReportObjects = []
    };

    private static ReportAnalysis WithSubreports(params string[] names) => new()
    {
        Parameters = [],
        ParametersExtended = new Dictionary<string, string>(),
        DataTables = [],
        TableLinks = [],
        Subreports = names.Select(n => new SubreportAnalysis { SubreportName = n, Parameters = ["MyParameter"], DataTables = [] }).ToList(),
        ReportObjects = []
    };

    private const string EmployeeCsv = "EMPLOYEE_ID,LAST_NAME,HIRED\nInt32,String,DateTime\n\"1\",\"Smith\",\"2020-01-02\"\n\"2\",\"\",\"\"\n";

    [Test]
    public void ACsvTable_BecomesATypedDataTable()
    {
        var data = new Data();
        data.AddData("EMPLOYEE", EmployeeCsv);

        var t = RequestTranslator.Translate(data, Analysis(("EMPLOYEE", ["EMPLOYEE_ID", "LAST_NAME", "HIRED"])));

        var dt = t.Overrides.Data!;
        Assert.Multiple(() =>
        {
            Assert.That(dt.Columns["EMPLOYEE_ID"]!.DataType, Is.EqualTo(typeof(int)));
            Assert.That(dt.Columns["HIRED"]!.DataType, Is.EqualTo(typeof(DateTime)));
            Assert.That(dt.Rows.Count, Is.EqualTo(2));
            Assert.That(dt.Rows[0]["EMPLOYEE_ID"], Is.EqualTo(1));
            Assert.That(dt.Rows[0]["HIRED"], Is.EqualTo(new DateTime(2020, 1, 2)));
            Assert.That(dt.Rows[1]["LAST_NAME"], Is.EqualTo(""), "a blank string column is empty, not null");
            Assert.That(dt.Rows[1]["HIRED"], Is.EqualTo(DBNull.Value), "a blank typed column is null");
            Assert.That(t.Warnings, Is.Empty);
        });
    }

    [Test]
    public void ATableNamedByIndex_OrCaseInsensitively_IsNotWarnedAbout_ButAnUnknownNameIs()
    {
        var analysis = Analysis(("EMPLOYEE", ["EMPLOYEE_ID"]));

        var byIndex = new Data(); byIndex.AddData("1", EmployeeCsv);
        var byCase = new Data(); byCase.AddData("employee", EmployeeCsv);
        var unknown = new Data(); unknown.AddData("Orders", EmployeeCsv);

        Assert.Multiple(() =>
        {
            Assert.That(RequestTranslator.Translate(byIndex, analysis).Warnings, Is.Empty);
            Assert.That(RequestTranslator.Translate(byCase, analysis).Warnings, Is.Empty);
            var t = RequestTranslator.Translate(unknown, analysis);
            Assert.That(t.Warnings, Has.Count.EqualTo(1));
            Assert.That(t.Warnings[0], Does.Contain("Orders").And.Contain("EMPLOYEE"));
            Assert.That(t.Overrides.Data, Is.Not.Null, "the data is still pushed; the engine has one table");
        });
    }

    [Test]
    public void AnEmptyTable_TakesTheTemplatesColumns()
    {
        var data = new Data();
        data.SetEmptyTable("EMPLOYEE");

        var t = RequestTranslator.Translate(data, Analysis(("EMPLOYEE", ["EMPLOYEE_ID", "LAST_NAME"])));

        Assert.That(t.Overrides.Data!.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName),
            Is.EqualTo(new[] { "EMPLOYEE_ID", "LAST_NAME" }));
        Assert.That(t.Overrides.Data.Rows.Count, Is.EqualTo(0));
    }

    // Roadmap 3.3 (#68): several main tables are one per Crystal table, by name or
    // index, for the engine to join with the template's links.
    [Test]
    public void SeveralTables_AreOnePerCrystalTable_ByNameOrIndex()
    {
        var data = new Data();
        data.AddData("orders", EmployeeCsv);
        data.AddData("1", EmployeeCsv);
        data.AddData("Nowhere", EmployeeCsv);

        var t = RequestTranslator.Translate(data, Analysis(("Customer", ["EMPLOYEE_ID"]), ("Orders", ["EMPLOYEE_ID"])));

        Assert.That(t.Overrides.Data, Is.Null);
        Assert.That(t.Overrides.TableData.Keys, Is.EquivalentTo(new[] { "Orders", "Customer" }));
        Assert.That(t.Overrides.TableData["Orders"].Rows.Count, Is.EqualTo(2));
        Assert.That(t.Warnings.Single(), Does.Contain("'Nowhere'"));
    }

    // Crystal counts a report's tables from 0, and callers written against it push them so. A
    // subreport's are counted apart from the main report's.
    [Test]
    public void TablesNumberedFromZero_AreCountedAsCrystalCountsThem()
    {
        var employee = new DataTableAnalysis { TableName = "Customer", ColumnNames = ["EMPLOYEE_ID"] };
        var orders = new DataTableAnalysis { TableName = "Orders", ColumnNames = ["OrderNo"] };
        var analysis = new ReportAnalysis
        {
            Parameters = [], ParametersExtended = new Dictionary<string, string>(), DataTables = [employee, orders], TableLinks = [], ReportObjects = [],
            Subreports = [new SubreportAnalysis { SubreportName = "Sub", ObjectName = "Subreport1", Parameters = [], DataTables = [orders, employee] },
                          new SubreportAnalysis { SubreportName = "Other", ObjectName = "Subreport2", Parameters = [], DataTables = [employee, orders] }]
        };
        var data = new Data();
        data.AddData("0", EmployeeCsv);
        data.SetEmptyTable("1");
        data.SubReportDataTables.Add(SubreportCsv("Sub", "1", EmployeeCsv));
        data.SetEmptyTable("Sub", "0");
        data.SubReportDataTables.Add(SubreportCsv("Other", "1", EmployeeCsv));
        data.SetEmptyTable("Other", "2");

        var t = RequestTranslator.Translate(data, analysis);

        static string[] Tables(IDictionary<string, DataTable> tables) =>
            tables.Select(kv => $"{kv.Key} {kv.Value.Columns[0].ColumnName} {kv.Value.Rows.Count}").ToArray();
        string[] expected = ["Customer EMPLOYEE_ID 2", "Orders OrderNo 0"];
        Assert.Multiple(() =>
        {
            Assert.That(Tables(t.Overrides.TableData), Is.EquivalentTo(expected));
            Assert.That(Tables(t.Overrides.SubreportTableData["Sub"]), Is.EquivalentTo(expected));
            Assert.That(Tables(t.Overrides.SubreportTableData["Other"]), Is.EquivalentTo(expected), "no table 0, so counted from 1");
            Assert.That(t.Warnings, Is.Empty);
        });
    }

    // The table 0 may come as data while the others come as CSV.
    [Test]
    public void AStreamedTableNumberedZero_IsTheFirstTable()
    {
        var orders = new DataTable();
        var data = new Data();
        data.AddData("1", EmployeeCsv);

        var t = RequestTranslator.Translate(data, Analysis(("Orders", ["OrderNo"]), ("Customer", ["EMPLOYEE_ID"])),
            [new PushedTable("0", null, () => orders)]);

        Assert.That(t.Overrides.TableData.Keys, Is.EquivalentTo(new[] { "Orders", "Customer" }));
        Assert.That(t.Overrides.TableData["Orders"], Is.SameAs(orders));
        Assert.That(t.Warnings, Is.Empty);
    }

    [Test]
    public void ASingleTableNumberedZero_IsNotWarnedAbout()
    {
        var data = new Data();
        data.AddData("0", EmployeeCsv);

        var t = RequestTranslator.Translate(data, Analysis(("EMPLOYEE", ["EMPLOYEE_ID"])));

        Assert.That(t.Overrides.Data!.Rows.Count, Is.EqualTo(2));
        Assert.That(t.Warnings, Is.Empty);
    }

    [Test]
    public void TwoTablesForTheSameCrystalTable_AreRefused()
    {
        var data = new Data();
        data.AddData("Orders", EmployeeCsv);
        data.AddData("2", EmployeeCsv);

        var ex = Assert.Throws<NotServiceableException>(() =>
            RequestTranslator.Translate(data, Analysis(("Customer", ["EMPLOYEE_ID"]), ("Orders", ["EMPLOYEE_ID"]))));
        Assert.That(ex!.Message, Does.Contain("'Orders'"));
    }

    [Test]
    public void AnEmptyTable_BesideAPushedOne_TakesItsTemplateColumns_InTableData()
    {
        var data = new Data();
        data.AddData("Orders", EmployeeCsv);
        data.SetEmptyTable("Customer");

        var t = RequestTranslator.Translate(data, Analysis(("Customer", ["ID", "Name"]), ("Orders", ["EMPLOYEE_ID"])));

        Assert.That(t.Overrides.TableData["Customer"].Columns.Cast<DataColumn>().Select(c => c.ColumnName), Is.EqualTo(new[] { "ID", "Name" }));
        Assert.That(t.Overrides.TableData["Customer"].Rows.Count, Is.EqualTo(0));
    }

    [Test]
    public void PushedTables_SitBesideCsvTables_MainAndSubreport()
    {
        var data = new Data();
        data.AddData("Customer", EmployeeCsv);
        var pushedOrders = new DataTable();
        pushedOrders.Columns.Add("X", typeof(int));
        pushedOrders.Rows.Add(7);
        var pushedSub = new DataTable();
        pushedSub.Columns.Add("Y", typeof(string));

        var analysis = Analysis(("Customer", ["EMPLOYEE_ID"]), ("Orders", ["X"]));
        analysis = new ReportAnalysis
        {
            Parameters = analysis.Parameters,
            ParametersExtended = analysis.ParametersExtended,
            DataTables = analysis.DataTables,
            TableLinks = analysis.TableLinks,
            Subreports = [new SubreportAnalysis { SubreportName = "Sub1", Parameters = [], DataTables = [new DataTableAnalysis { TableName = "T", ColumnNames = ["Y"] }] }],
            ReportObjects = analysis.ReportObjects
        };

        var t = RequestTranslator.Translate(data, analysis,
            [new PushedTable("Orders", null, () => pushedOrders), new PushedTable("T", "Sub1.rpt", () => pushedSub)]);

        Assert.That(t.Overrides.TableData.Keys, Is.EquivalentTo(new[] { "Customer", "Orders" }));
        Assert.That(t.Overrides.TableData["Orders"], Is.SameAs(pushedOrders));
        Assert.That(t.Overrides.SubreportData["Sub1"], Is.SameAs(pushedSub));
    }

    private static ReportAnalysis WithSubreportTables(params (string Subreport, string Table, string[] Columns)[] subreports) => new()
    {
        Parameters = [],
        ParametersExtended = new Dictionary<string, string>(),
        DataTables = [],
        TableLinks = [],
        Subreports = subreports.Select(s => new SubreportAnalysis
        {
            SubreportName = s.Subreport,
            Parameters = [],
            DataTables = [new DataTableAnalysis { TableName = s.Table, ColumnNames = s.Columns }]
        }).ToList(),
        ReportObjects = []
    };

    // A subreport table as the client sends it. Data has no AddData overload taking CSV text for
    // a subreport: a string there binds to the IEnumerable<T> overload, as characters.
    private static SubReports SubreportCsv(string reportName, string tableName, string csv) =>
        new() { ReportName = reportName, TableName = tableName, DataTable = csv };

    // A subreport's table is pushed under the name the client gives the subreport, which the
    // Crystal runtime's callers usually write as the imported file's name.
    [Test]
    public void SubreportData_LandsOnTheSubreportTheClientNames()
    {
        var data = new Data();
        data.SubReportDataTables.Add(SubreportCsv("Sub1.rpt", "EMPLOYEE", EmployeeCsv));

        var t = RequestTranslator.Translate(data, WithSubreportTables(("Sub1", "EMPLOYEE", ["EMPLOYEE_ID"]), ("Sub2", "OTHER", ["X"])));

        Assert.That(t.Overrides.SubreportData.Keys, Is.EqualTo(new[] { "Sub1" }));
        var table = t.Overrides.SubreportData["Sub1"];
        Assert.That(table.Rows.Count, Is.EqualTo(2));
        Assert.That(table.Columns["EMPLOYEE_ID"]!.DataType, Is.EqualTo(typeof(int)));
        Assert.That(t.Warnings, Is.Empty);
    }

    [Test]
    public void AnEmptySubreportTable_HasTheSubreportsOwnColumns()
    {
        var data = new Data();
        data.SetEmptyTable("Sub1", "EMPLOYEE");

        var t = RequestTranslator.Translate(data, WithSubreportTables(("Sub1", "EMPLOYEE", ["EMPLOYEE_ID", "LAST_NAME"])));

        var table = t.Overrides.SubreportData["Sub1"];
        Assert.That(table.Rows.Count, Is.EqualTo(0));
        Assert.That(table.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName), Is.EqualTo(new[] { "EMPLOYEE_ID", "LAST_NAME" }));
    }

    [Test]
    public void SeveralTablesForASubreportTheTemplateDoesNotHave_AreSkipped()
    {
        var data = new Data();
        data.SubReportDataTables.Add(SubreportCsv("Signup", "Keys", EmployeeCsv));
        data.SetEmptyTable("Signup.rpt", "Logo");

        var none = RequestTranslator.Translate(data, Analysis(("EMPLOYEE", ["EMPLOYEE_ID"])));
        var another = RequestTranslator.Translate(data, WithSubreportTables(("Sub1", "EMPLOYEE", ["EMPLOYEE_ID"])));

        Assert.Multiple(() =>
        {
            Assert.That(none.Overrides.SubreportData, Is.Empty);
            Assert.That(none.Warnings, Is.EqualTo(new[]
            {
                "SubReportDataTables: no subreport named 'Signup' (the report has none); table 'Keys' is skipped",
                "SubReportDataTables: no subreport named 'Signup.rpt' (the report has none); table 'Logo' is skipped"
            }));
            Assert.That(another.Overrides.SubreportData, Is.Empty, "the only subreport has no such table, so it keeps its own data");
            Assert.That(another.Warnings, Has.Count.EqualTo(2).And.All.Contains("(the report has Sub1)"));
        });
    }

    // Some callers name a subreport by a name the template does not record. The only subreport
    // there is takes the table when it has one of that name.
    [Test]
    public void ATableForAnUnknownSubreport_GoesToTheOnlyOne_WhenItHasThatTable()
    {
        var data = new Data();
        data.SubReportDataTables.Add(SubreportCsv("Staff list", "employee", EmployeeCsv));

        var t = RequestTranslator.Translate(data, WithSubreportTables(("Sub1", "EMPLOYEE", ["EMPLOYEE_ID"])));

        Assert.That(t.Overrides.SubreportData["Sub1"].Rows.Count, Is.EqualTo(2));
        Assert.That(t.Warnings.Single(), Does.Contain("applied to the report's only subreport, 'Sub1'"));
    }

    // Callers that do not know which name a template uses push the table under both. Crystal
    // finds a subreport by its exact name, so that push is the one that prints.
    [TestCase("Sub1", "Sub1.rpt", "Sub1")]
    [TestCase("Sub1.rpt", "Sub1", "Sub1")]
    [TestCase("Sub1.rpt", "Sub1", "Sub1.rpt")]
    public void ATablePushedUnderBothNames_IsOneTable(string first, string second, string subreport)
    {
        const string other = "EMPLOYEE_ID,LAST_NAME,HIRED\nInt32,String,DateTime\n\"3\",\"Other\",\"2020-01-02\"\n";
        var analysis = WithSubreportTables((subreport, "EMPLOYEE", ["EMPLOYEE_ID"]));
        var same = new Data();
        same.SubReportDataTables.Add(SubreportCsv(first, "EMPLOYEE", EmployeeCsv));
        same.SubReportDataTables.Add(SubreportCsv(second, "Employee", EmployeeCsv));
        var different = new Data();
        different.SubReportDataTables.Add(SubreportCsv(first, "EMPLOYEE", first == subreport ? EmployeeCsv : other));
        different.SubReportDataTables.Add(SubreportCsv(second, "EMPLOYEE", second == subreport ? EmployeeCsv : other));

        var t = RequestTranslator.Translate(same, analysis);
        var d = RequestTranslator.Translate(different, analysis);

        Assert.Multiple(() =>
        {
            Assert.That(t.Overrides.SubreportData[subreport].Rows.Count, Is.EqualTo(2));
            Assert.That(t.Warnings, Is.Empty);
            Assert.That(d.Overrides.SubreportData[subreport].Rows[0]["LAST_NAME"], Is.EqualTo("Smith"));
            Assert.That(d.Warnings.Single(), Does.Contain("table 'EMPLOYEE' is pushed 2 times").And.EndsWith($"the last pushed to '{subreport}' is used"));
        });
    }

    [Test]
    public void AnEmptyTablePushedUnderBothNames_IsOneTable()
    {
        var data = new Data();
        data.SetEmptyTable("Sub1", "EMPLOYEE");
        data.SetEmptyTable("Sub1.rpt", "EMPLOYEE");

        var t = RequestTranslator.Translate(data, WithSubreportTables(("Sub1", "EMPLOYEE", ["EMPLOYEE_ID"])));

        Assert.That(t.Overrides.SubreportData["Sub1"].Rows.Count, Is.EqualTo(0));
        Assert.That(t.Warnings, Is.Empty);
    }

    // One table is a subreport's data whatever it is called; several are one per Crystal
    // table, by name or index, which the engine joins with the subreport's links.
    [Test]
    public void SeveralTablesForOneSubreport_GoToItsTablesByName()
    {
        var analysis = new ReportAnalysis
        {
            Parameters = [], ParametersExtended = new Dictionary<string, string>(), DataTables = [], TableLinks = [], ReportObjects = [],
            Subreports = [new SubreportAnalysis
            {
                SubreportName = "cardslip.rpt", ObjectName = "Subreport2", Parameters = [],
                DataTables = [new DataTableAnalysis { TableName = "Payment", ColumnNames = ["EMPLOYEE_ID"] },
                              new DataTableAnalysis { TableName = "Wording", ColumnNames = ["Lang", "Thanks"] }]
            }]
        };
        var data = new Data();
        data.SubReportDataTables.Add(SubreportCsv("CardSlip", "payment", EmployeeCsv));
        data.SubReportDataTables.Add(SubreportCsv("cardslip.rpt", "1", EmployeeCsv));
        data.SubReportDataTables.Add(SubreportCsv("cardslip", "Spare", EmployeeCsv));
        data.SetEmptyTable("Subreport2", "Wording");

        var t = RequestTranslator.Translate(data, analysis);

        Assert.Multiple(() =>
        {
            Assert.That(t.Overrides.SubreportData, Is.Empty);
            var tables = t.Overrides.SubreportTableData["cardslip.rpt"];
            Assert.That(tables.Keys, Is.EquivalentTo(new[] { "Payment", "Wording" }));
            Assert.That(tables["Payment"].Rows.Count, Is.EqualTo(2));
            Assert.That(tables["Wording"].Rows.Count, Is.EqualTo(0));
            Assert.That(tables["Wording"].Columns.Contains("Thanks"), Is.True);
            Assert.That(t.Warnings, Is.EqualTo(new[] { "SubReportDataTables (cardslip.rpt): the subreport has no table named 'Spare' (it has Payment, Wording); it is not used" }));
        });
    }

    [Test]
    public void SubreportData_ForNoSubreportItCanResolve_IsAWarning()
    {
        var data = new Data();
        data.SubReportDataTables.Add(SubreportCsv("Nope", "EMPLOYEE", EmployeeCsv));

        var t = RequestTranslator.Translate(data, WithSubreportTables(("Sub1", "A", ["X"]), ("Sub2", "B", ["Y"])));

        Assert.That(t.Overrides.SubreportData, Is.Empty);
        Assert.That(t.Warnings.Single(), Does.StartWith("SubReportDataTables: no subreport named 'Nope'"));
    }

    [TestCase(ExportTypes.PDF, ExportFormat.Pdf)]
    [TestCase(ExportTypes.CSV, ExportFormat.Csv)]
    [TestCase(ExportTypes.Excel, ExportFormat.Excel)]
    [TestCase(ExportTypes.ExcelDataOnly, ExportFormat.ExcelDataOnly)]
    [TestCase(ExportTypes.RichText, ExportFormat.Rtf)]
    public void ExportTypes_WithAnEquivalent_Map(ExportTypes exportAs, ExportFormat expected)
    {
        Assert.That(RequestTranslator.MapFormat(exportAs), Is.EqualTo(expected));
    }

    [TestCase(ExportTypes.CrystalReport)]
    [TestCase(ExportTypes.TEXT)]
    [TestCase(ExportTypes.WordDoc)]
    public void ExportTypes_WithoutAnEquivalent_AreRefused(ExportTypes exportAs)
    {
        Assert.Throws<NotServiceableException>(() => RequestTranslator.MapFormat(exportAs));
    }

    [Test]
    public void Moves_MapAxisAmountAndRelative()
    {
        var data = new Data();
        data.MoveObjectPosition.Add(new MoveObjects { ObjectName = "Text1", Move = 100, Type = MoveType.ABSOLUTE, Pos = MovePosition.TOP });
        data.MoveObjectPosition.Add(new MoveObjects { ObjectName = "Text2", Move = -5, Type = MoveType.RELATIVE, Pos = MovePosition.LEFT });

        var moves = RequestTranslator.Translate(data, Analysis()).Overrides.MoveObjectPosition;

        Assert.Multiple(() =>
        {
            Assert.That(moves[0].ObjectName, Is.EqualTo("Text1"));
            Assert.That(moves[0].Axis, Is.EqualTo(MoveAxis.Top));
            Assert.That(moves[0].Amount, Is.EqualTo(100));
            Assert.That(moves[0].Relative, Is.False);
            Assert.That(moves[1].Axis, Is.EqualTo(MoveAxis.Left));
            Assert.That(moves[1].Amount, Is.EqualTo(-5));
            Assert.That(moves[1].Relative, Is.True);
        });
    }

    [Test]
    public void TheRest_IsCopiedAcross_AndSortByTakesTableDotField()
    {
        var data = new Data
        {
            Parameters = { ["Region"] = "West", ["Year"] = 2020 },
            Suppress = { ["Text1"] = true },
            CanGrow = { ["Text2"] = true },
            Resize = { ["Text3"] = 1440 },
            ObjectText = { ["Text4"] = "hello" },
            FormulaFieldText = { ["@f"] = "1 + 1" },
            SortByField = { ["EMPLOYEE"] = "LAST_NAME" },
            RecordSelectionFormula = "{EMPLOYEE.EMPLOYEE_ID} > 0"
        };

        var o = RequestTranslator.Translate(data, Analysis()).Overrides;

        Assert.Multiple(() =>
        {
            Assert.That(o.Parameters["Region"], Is.EqualTo("West"));
            Assert.That(o.Parameters["Year"], Is.EqualTo(2020));
            Assert.That(o.Suppress["Text1"], Is.True);
            Assert.That(o.CanGrow["Text2"], Is.True);
            Assert.That(o.Resize["Text3"], Is.EqualTo(1440));
            Assert.That(o.ObjectText["Text4"], Is.EqualTo("hello"));
            Assert.That(o.FormulaFieldText["@f"], Is.EqualTo("1 + 1"));
            Assert.That(o.SortByFieldName, Is.EqualTo("EMPLOYEE.LAST_NAME"));
            Assert.That(o.RecordSelectionFormula, Is.EqualTo("{EMPLOYEE.EMPLOYEE_ID} > 0"));
        });
    }

    [Test]
    public void SubreportParameters_ResolveTheClientsName_ToTheTemplatesName()
    {
        var values = new Dictionary<string, object> { ["MyParameter"] = "x" };

        var exact = new Data { SubReportParameters = { new SubReportParameters { ReportName = "Sub1", Parameters = values } } };
        var withExtension = new Data { SubReportParameters = { new SubReportParameters { ReportName = "Sub1.rpt", Parameters = values } } };
        var onlyOne = new Data { SubReportParameters = { new SubReportParameters { ReportName = "the_dotnet_dataset_report_with_params", Parameters = values } } };
        var none = new Data { SubReportParameters = { new SubReportParameters { ReportName = "Nope", Parameters = values } } };

        Assert.Multiple(() =>
        {
            Assert.That(RequestTranslator.Translate(exact, WithSubreports("Sub1")).Overrides.SubreportParameters.Keys, Is.EqualTo(new[] { "Sub1" }));
            Assert.That(RequestTranslator.Translate(withExtension, WithSubreports("Sub1")).Overrides.SubreportParameters.Keys, Is.EqualTo(new[] { "Sub1" }));

            var t = RequestTranslator.Translate(onlyOne, WithSubreports("Subreport1"));
            Assert.That(t.Overrides.SubreportParameters.Keys, Is.EqualTo(new[] { "Subreport1" }), "the only subreport gets it");
            Assert.That(t.Warnings, Has.Count.EqualTo(1));

            var miss = RequestTranslator.Translate(none, WithSubreports("Sub1", "Sub2"));
            Assert.That(miss.Overrides.SubreportParameters, Is.Empty);
            Assert.That(miss.Warnings, Has.Count.EqualTo(1));
            Assert.That(miss.Warnings[0], Does.Contain("Nope"));
        });
    }
}
