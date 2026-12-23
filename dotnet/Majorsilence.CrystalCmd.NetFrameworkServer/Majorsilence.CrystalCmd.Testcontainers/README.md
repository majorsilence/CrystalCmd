# Majorsilence.CrystalCmd.Testcontainers

Renders Crystal Reports templates in integration tests, with
[Testcontainers for .NET](https://dotnet.testcontainers.org/). It starts the CrystalCmd API,
the [Majorsilence.Crystal](https://github.com/majorsilence/majorsilence.crystal) worker and a
PostgreSQL queue in containers. It needs Docker, on amd64 or arm64, and no SAP runtime.

```csharp
using Majorsilence.CrystalCmd.Client;
using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.Common.V2;
using Majorsilence.CrystalCmd.Testcontainers;

public class InvoiceReportTests
{
    private readonly CrystalCmdContainers _crystal = new();

    [OneTimeSetUp]
    public Task Start() => _crystal.StartAsync();

    [OneTimeTearDown]
    public async Task Stop() => await _crystal.DisposeAsync();

    [Test]
    public async Task Invoice_renders_to_pdf()
    {
        var tables = new ReportTables()
            .Add("Invoice", TableData.From(new[] { new Invoice { Number = 1, Total = 12.50m } }));

        using var client = _crystal.CreateClient();
        await using var template = File.OpenRead("invoice.rpt");
        using var pdf = new MemoryStream();
        await client.ExportAsync(template, new ReportRequestV2 { ExportAs = ExportTypes.PDF }, tables, pdf);
        // Assert on the PDF, with PdfPig for example.
    }
}
```

`BaseAddress`, `Username` and `Password` configure an application under test that calls
CrystalCmd itself, through the v1 or the v2 API. `GetLogsAsync` returns the API's and the worker's output.

## Images

The package runs the images of its own version, so updating the package updates CrystalCmd.
Set `CrystalCmdOptions.ApiImage` and `WorkerImage` to use others, such as a private registry's:

```csharp
new CrystalCmdContainers(new CrystalCmdOptions
{
    ApiImage = "registry.example.com/crystalcmd-api:2.0.18",
    WorkerImage = "registry.example.com/crystalcmd-rptengine-worker:2.0.18",
    Culture = "en_CA.UTF-8",
});
```

## Limits

- Reports render with Majorsilence.Crystal, not the SAP runtime. Use it to test that a report
  renders and shows the right data, not that it matches Crystal's output exactly.
- A report it cannot render, such as one with a chart or a cross-tab, is refused with HTTP 400.
  [The serviceable rule](https://github.com/majorsilence/CrystalCmd#the-serviceable-rule) lists
  what it takes.
