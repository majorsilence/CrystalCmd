using System.Data;
using Majorsilence.Crystal.RptEngine;
using Majorsilence.Crystal.Runtime;
using Majorsilence.CrystalCmd.Common;

namespace Majorsilence.CrystalCmd.RptEngine;

/// <summary>
/// A table that arrives as data rather than CSV text: a v2 request's Arrow segments, loaded
/// when the translator needs it.
/// </summary>
public sealed class PushedTable
{
    public PushedTable(string tableName, string? subReportName, Func<DataTable> load)
    {
        TableName = tableName ?? throw new ArgumentNullException(nameof(tableName));
        SubReportName = string.IsNullOrEmpty(subReportName) ? null : subReportName;
        Load = load ?? throw new ArgumentNullException(nameof(load));
    }

    public string TableName { get; }
    public string? SubReportName { get; }
    public Func<DataTable> Load { get; }
}

/// <summary>A request translated into what the engine takes, plus what was skipped on the way.</summary>
public sealed class TranslatedRequest
{
    public required RuntimeOverrides Overrides { get; init; }
    public required ExportFormat Format { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
}

/// <summary>
/// Turns a CrystalCmd request (<see cref="Data"/>) into the engine's
/// <see cref="RuntimeOverrides"/> and <see cref="ExportFormat"/>, with the conventions the
/// Crystal Reports worker's callers rely on: tables by name, matched case-insensitively, or
/// by index, the first being 0 when the request pushes a table 0 and 1 when not; CSV tables in the client's header/type/rows format, or tables pushed
/// as data (<see cref="PushedTable"/>); an empty table built from the template's own columns;
/// subreports named as the client names them. One table is the report's or subreport's
/// flattened data; several are one per Crystal table, joined by the engine with the links the
/// template records. What the engine cannot take is refused up front with the rule it breaks
/// (<see cref="NotServiceableException"/>); what it can take but will not use is a warning.
/// </summary>
public static class RequestTranslator
{
    /// <param name="pushed">Tables that arrive as data (a v2 request's), beside any CSV tables in <paramref name="data"/>.</param>
    public static TranslatedRequest Translate(Data data, ReportAnalysis analysis, IReadOnlyList<PushedTable>? pushed = null)
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        if (analysis is null) throw new ArgumentNullException(nameof(analysis));
        var warnings = new List<string>();

        var format = MapFormat(data.ExportAs);

        var overrides = new RuntimeOverrides { RecordSelectionFormula = data.RecordSelectionFormula };
        var streamed = pushed ?? Array.Empty<PushedTable>();

        int firstIndex = FirstIndex(data.DataTables.Keys.Concat(data.EmptyDataTables).Concat(streamed.Where(p => p.SubReportName is null).Select(p => p.TableName)));

        // The main report's tables, whichever way each arrived.
        var mainTables = data.DataTables.Select(kv => (Name: kv.Key, Label: "DataTables", Load: (Func<DataTable>)(() => CsvTableReader.CreateTableEtl(kv.Value))))
            .Concat(streamed.Where(p => p.SubReportName is null).Select(p => (Name: p.TableName, Label: "Tables", Load: p.Load)))
            .Concat(data.EmptyDataTables.Select(name => (Name: name, Label: "EmptyDataTables",
                Load: (Func<DataTable>)(() => EmptyTable(name, analysis.DataTables, firstIndex, warnings, "EmptyDataTables")))))
            .ToList();

        if (mainTables.Count == 1)
        {
            // One table is the report's data whatever it is called, as the Crystal runtime's
            // callers have always pushed it.
            var only = mainTables[0];
            CheckTableName(only.Name, analysis.DataTables, firstIndex, warnings, only.Label);
            overrides.Data = only.Load();
        }
        else if (mainTables.Count > 1)
        {
            // One table per Crystal table; the engine joins them with the template's links.
            foreach (var table in mainTables)
            {
                var target = FindTable(table.Name, analysis.DataTables, firstIndex);
                if (target is null)
                {
                    warnings.Add($"{table.Label}: the report has no table named '{table.Name}' (it has {string.Join(", ", analysis.DataTables.Select(t => t.TableName))}); it is not used");
                    continue;
                }
                if (overrides.TableData.ContainsKey(target.TableName))
                    throw new NotServiceableException($"The request pushes more than one table for the report's table '{target.TableName}'.");
                overrides.TableData[target.TableName] = table.Load();
            }
        }

        SubreportTables(data, streamed, analysis, overrides, warnings);

        foreach (var kv in data.Parameters)
            overrides.Parameters[kv.Key] = kv.Value;

        foreach (var sp in data.SubReportParameters)
        {
            if (sp.Parameters is null || sp.Parameters.Count == 0) continue;
            string? target = ResolveSubreportName(sp.ReportName, analysis, warnings, "SubReportParameters");
            if (target is null) continue;
            if (!overrides.SubreportParameters.TryGetValue(target, out var bag))
                overrides.SubreportParameters[target] = bag = new Dictionary<string, object?>();
            foreach (var kv in sp.Parameters)
                bag[kv.Key] = kv.Value;
        }

        foreach (var kv in data.Suppress) overrides.Suppress[kv.Key] = kv.Value;
        foreach (var kv in data.CanGrow) overrides.CanGrow[kv.Key] = kv.Value;
        foreach (var kv in data.Resize) overrides.Resize[kv.Key] = kv.Value;
        foreach (var kv in data.ObjectText) overrides.ObjectText[kv.Key] = kv.Value;
        foreach (var kv in data.FormulaFieldText) overrides.FormulaFieldText[kv.Key] = kv.Value;

        if (data.SortByField.Count > 0)
        {
            var first = data.SortByField.First();
            overrides.SortByFieldName = $"{first.Key}.{first.Value}";
            if (data.SortByField.Count > 1)
                warnings.Add($"SortByField: {data.SortByField.Count} entries given; only the first ({first.Key}.{first.Value}) applies, as the report has one primary sort");
        }

        foreach (var move in data.MoveObjectPosition)
        {
            overrides.MoveObjectPosition.Add(new MoveObjectOverride
            {
                ObjectName = move.ObjectName,
                Axis = move.Pos == MovePosition.TOP ? MoveAxis.Top : MoveAxis.Left,
                Amount = move.Move,
                Relative = move.Type == MoveType.RELATIVE
            });
        }

        return new TranslatedRequest { Overrides = overrides, Format = format, Warnings = warnings };
    }

    // Tables pushed to subreports, each resolved to the subreport the template names. One the
    // template does not have is skipped with a warning, as the Crystal worker skips it: a
    // caller serving many templates pushes for every subreport any of them might have. One
    // table is the subreport's data whatever it is called, as the main report's is; the same
    // table pushed twice is one table. An empty table gets the subreport's own columns.
    private static void SubreportTables(Data data, IReadOnlyList<PushedTable> streamed, ReportAnalysis analysis,
        RuntimeOverrides overrides, List<string> warnings)
    {
        // In the order the Crystal worker binds them.
        var pushed = data.SubReportDataTables
            .Select(s => new SubreportPush(s.ReportName, s.TableName, s.DataTable, s.DataTable is null ? null : () => CsvTableReader.CreateTableEtl(s.DataTable)))
            .Concat(streamed.Where(p => p.SubReportName is not null).Select(p => new SubreportPush(p.SubReportName!, p.TableName, null, p.Load)))
            .Concat(data.EmptySubReportDataTables.Select(s => new SubreportPush(s.ReportName, s.TableName, null, null)));

        var bySubreport = pushed
            .Select(p => (Target: ResolveSubreport(p.ReportName, analysis, warnings, "SubReportDataTables", p.TableName ?? string.Empty), Push: p))
            .Where(p => p.Target is not null)
            .GroupBy(p => p.Target!, p => p.Push);
        foreach (var subreport in bySubreport)
        {
            string target = subreport.Key.SubreportName;
            var tables = subreport.Key.DataTables;
            int firstIndex = FirstIndex(subreport.Select(p => p.TableName));
            var distinct = subreport
                .GroupBy(p => FindTable(p.TableName ?? string.Empty, tables, firstIndex)?.TableName ?? p.TableName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(g => OnePush(g.ToList(), g.Key, target, warnings))
                .ToList();
            DataTable Load(SubreportPush push) => push.Load is null
                ? EmptyTable(push.TableName ?? string.Empty, tables, firstIndex, warnings, $"EmptySubReportDataTables ({target})")
                : push.Load();

            if (distinct.Count == 1)
            {
                if (!string.IsNullOrEmpty(distinct[0].TableName))
                    CheckTableName(distinct[0].TableName!, tables, firstIndex, warnings, $"SubReportDataTables ({target})");
                overrides.SubreportData[target] = Load(distinct[0]);
                continue;
            }

            // One table per Crystal table; the engine joins them with the subreport's links.
            var joined = overrides.SubreportTableData[target] = new Dictionary<string, DataTable>(StringComparer.OrdinalIgnoreCase);
            foreach (var push in distinct)
            {
                if (FindTable(push.TableName ?? string.Empty, tables, firstIndex) is { } table)
                    joined[table.TableName] = Load(push);
                else
                    warnings.Add($"SubReportDataTables ({target}): the subreport has no table named '{push.TableName}' (it has {string.Join(", ", tables.Select(t => t.TableName))}); it is not used");
            }
        }
    }

    /// <param name="Csv">The table's CSV text, when it came as that.</param>
    /// <param name="Load">Null for an empty table.</param>
    private sealed record SubreportPush(string ReportName, string? TableName, string? Csv, Func<DataTable>? Load);

    // Callers that do not know which name a template uses push the same table under "Sub" and
    // "Sub.rpt". Crystal finds a subreport only by its exact name, and the last table bound to
    // it is the one that prints, so that is the one kept.
    private static SubreportPush OnePush(List<SubreportPush> pushes, string tableName, string target, List<string> warnings)
    {
        var kept = pushes.LastOrDefault(p => p.ReportName == target) ?? pushes[^1];
        // Tables that arrive as data are not loaded to compare them.
        bool Same(SubreportPush p) => ReferenceEquals(p, kept)
            || (p.Csv is not null ? p.Csv == kept.Csv : p.Load is null && kept.Load is null);
        if (!pushes.All(Same))
            warnings.Add($"SubReportDataTables ({target}): table '{tableName}' is pushed {pushes.Count} times, to {string.Join(" and ", pushes.Select(p => $"'{p.ReportName}'").Distinct())}; the last pushed to '{kept.ReportName}' is used");
        return kept;
    }

    /// <summary>The engine's format for a request's export type, or a refusal for the three with no equivalent.</summary>
    public static ExportFormat MapFormat(ExportTypes exportAs) => exportAs switch
    {
        ExportTypes.PDF => ExportFormat.Pdf,
        ExportTypes.CSV => ExportFormat.Csv,
        ExportTypes.Excel => ExportFormat.Excel,
        ExportTypes.ExcelDataOnly => ExportFormat.ExcelDataOnly,
        ExportTypes.RichText => ExportFormat.Rtf,
        ExportTypes.CrystalReport => throw new NotServiceableException("Export type CrystalReport returns the template itself; this backend has no equivalent."),
        ExportTypes.TEXT => throw new NotServiceableException("Export type TEXT has no equivalent on this backend."),
        ExportTypes.WordDoc => throw new NotServiceableException("Export type WordDoc has no equivalent on this backend; RichText is the nearest, and Word opens it."),
        _ => throw new NotServiceableException($"Export type {exportAs} is not known to this backend.")
    };

    // The engine has one flattened table, so whatever table the caller named receives the
    // data. The name is still checked against the template, as the Crystal runtime's
    // callers are told when a table is not found.
    private static void CheckTableName(string name, IReadOnlyList<DataTableAnalysis> tables, int first, List<string> warnings, string label)
    {
        if (tables.Count == 0) return;
        if (FindTable(name, tables, first) is null)
            warnings.Add($"{label}: the report has no table named '{name}' (it has {string.Join(", ", tables.Select(t => t.TableName))}); the data is pushed to the report's single table anyway");
    }

    // The index the first table goes by in a request for one report. Crystal counts from 0,
    // and so do callers written against it; a request that pushes no table 0 counts from 1.
    private static int FirstIndex(IEnumerable<string?> names) =>
        names.Any(n => int.TryParse(n, out int index) && index == 0) ? 0 : 1;

    private static DataTableAnalysis? FindTable(string name, IReadOnlyList<DataTableAnalysis> tables, int first)
    {
        if (int.TryParse(name, out int index))
            return index >= first && index - first < tables.Count ? tables[index - first] : null;
        return tables.FirstOrDefault(t => string.Equals(t.TableName, name, StringComparison.OrdinalIgnoreCase));
    }

    // An empty table with the template's own columns, so every field resolves and prints
    // nothing, which is what the Crystal runtime's callers get from an empty DataTable
    // built from the report's schema. Column types are not in the analysis; strings do.
    private static DataTable EmptyTable(string name, IReadOnlyList<DataTableAnalysis> tables, int first, List<string> warnings, string label)
    {
        var table = FindTable(name, tables, first) ?? (tables.Count == 1 ? tables[0] : null);
        var dt = new DataTable();
        if (table is null)
        {
            warnings.Add($"{label}: no columns known for '{name}'; the report renders with no data");
            return dt;
        }
        foreach (var column in table.ColumnNames)
            dt.Columns.Add(column, typeof(string));
        return dt;
    }

    // Callers name a subreport the way the Crystal runtime does, usually the imported
    // file's name with or without ".rpt"; the template may record the placed object's name
    // ("Subreport1"). Exact first, then without the extension on either, then the only
    // subreport there is; otherwise a warning and the values are skipped.
    private static string? ResolveSubreportName(string requested, ReportAnalysis analysis, List<string> warnings, string label) =>
        ResolveSubreport(requested, analysis, warnings, label, null)?.SubreportName;

    // Given a table's name, the only subreport takes it when it has a table of that name: a
    // caller also pushes tables for subreports this template does not have.
    private static SubreportAnalysis? ResolveSubreport(string requested, ReportAnalysis analysis, List<string> warnings, string label, string? tableName)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            warnings.Add($"{label}: an entry has no ReportName and is skipped");
            return null;
        }
        // By the imported file's name first, then by the placed object's.
        static string Bare(string n) => n.EndsWith(".rpt", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
        var hit = analysis.Subreports.FirstOrDefault(s => string.Equals(s.SubreportName, requested, StringComparison.OrdinalIgnoreCase))
               ?? analysis.Subreports.FirstOrDefault(s => string.Equals(Bare(s.SubreportName), Bare(requested.Trim()), StringComparison.OrdinalIgnoreCase))
               ?? analysis.Subreports.FirstOrDefault(s => string.Equals(Bare(s.ObjectName), Bare(requested.Trim()), StringComparison.OrdinalIgnoreCase));
        if (hit is not null) return hit;
        if (analysis.Subreports.Count == 1
            && (tableName is null || analysis.Subreports[0].DataTables.Any(t => string.Equals(t.TableName, tableName, StringComparison.OrdinalIgnoreCase))))
        {
            warnings.Add($"{label}: no subreport named '{requested}'; applied to the report's only subreport, '{analysis.Subreports[0].SubreportName}'");
            return analysis.Subreports[0];
        }
        warnings.Add($"{label}: no subreport named '{requested}' (the report has {(analysis.Subreports.Count == 0 ? "none" : string.Join(", ", analysis.Subreports.Select(s => s.SubreportName)))}); {(string.IsNullOrEmpty(tableName) ? "" : $"table '{tableName}' is ")}skipped");
        return null;
    }
}
