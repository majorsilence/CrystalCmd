If you are looking for a production crystal reports server look into [SAP Crystal Server](https://www.sap.com/canada/products/technology-platform/crystal-server.html).

# What is CrystalCmd

**CrystalCMD** is a C#/dotnet and Java program that loads JSON files into Crystal Reports to produce PDFs. Initially an experimental proof of concept, it demonstrates generating Crystal Reports on Linux using Java and .NET framework (wine).

The main focus is the c#/dotnet implementation running within Windows/IIS and Linux/Wine.

**Key Features:**

- PDF Generation: Converts JSON (with embedded csv) data into PDF reports with Crystal Reports templates.
- Command Line & Server Modes: Supports both modes; server mode is recommended for better performance.
- Cross-Platform: Works on Linux and can run .NET implementations using Wine.

# Use cases
- Provide a path for porting a asp.net framework site from windows and iis to asp.net dotnet core net6.0 or newer on linux
- Provide support for developers to work on projects that use dotnet crystal reports while using a mac
- Provide a way to fence off legacy crystal reports behind a web api

# Development
CrystalCMD is developed with the following work flow:

* Nothing happens for months/years
* Someone needs it to do something it doesn't already do
* That person implements that something and submits a pull request
* Repeat if it doesn't have a feature that you want it to have, add it
    * If it has a bug you need fixed, fix it

## Releasing

The version is set in one place, `<Version>` in
`dotnet/Majorsilence.CrystalCmd.NetFrameworkServer/Directory.Build.props`, and the release tag
must equal it. A tag that does not match fails the release before anything is built.

1. Set `<Version>`, `<AssemblyVersion>` and `<FileVersion>` to the new version (e.g. `2.1.0`) and
   merge that change to `main`.
2. Tag that commit `v` + the version and push the tag:
   `git tag v2.1.0 && git push origin v2.1.0`.
3. The [Release](.github/workflows/release.yml) workflow builds the zips, NuGet packages and
   SBOMs on Windows and creates a **draft** GitHub Release with them attached.
4. Review the draft and click **Publish release**. The
   [Publish to nuget.org](.github/workflows/publish-nuget.yml) workflow then pushes the
   release's packages to nuget.org with Trusted Publishing, so no API key is stored in the
   repository. It refuses any package whose version is not the release's.
   The [Publish to Docker Hub](.github/workflows/publish-docker.yml) workflow tests and pushes
   the API and Majorsilence.Crystal worker images at the same time. The
   `Majorsilence.CrystalCmd.Testcontainers` package runs the images of its own version, so it
   does not work until that finishes.
5. Set the version in `dotnet/docker/VERSION_CRYSTALCMD` and the `A_CRYSTALCMD_VERSION` defaults
   beside it, which local, compose and `build.sh` builds use. The Wine images are published by
   hand, with `dotnet/docker/build.sh`.

# Git history rewrite (June 2026)

The git history was rewritten with `git filter-repo` to remove the SAP Crystal Reports
runtime jars (and an old committed build artifact) from **all** commits. They were removed
because the SAP Crystal runtime is proprietary and must not be redistributed in source
control, and because the binaries bloated the repository (the `.git` directory shrank from
~165 MB to ~2 MB).

Consequences:

* **Every commit SHA before the rewrite changed.** If you have an older clone, re-clone or
  hard-reset to the rewritten history — old branches reference commits that no longer exist.
* `java/CrystalCmd/lib/` no longer contains the jars. Reconstruct it before building with
  `scripts/download-crystal-libs.sh` (or `.ps1` on Windows) — see `java/CrystalCmd/lib/README.md`.

# Example usage

Note that, when using the command line option, this is very slow and highly recommended to use the server option.

test server: c.majorsilence.com

- https://c.majorsilence.com/status
- https://c.majorsilence.com/export

Example running from base CrystalCmd folder.

```bash
curl https://c.majorsilence.com/status

curl -u "username:password" -F "reportdata=@test.json" -F "reporttemplate=@the_dataset_report.rpt" https://c.majorsilence.com/export --output testout.pdf

# test localhost
curl -u "username:password" -F "reportdata=@test.json" -F "reporttemplate=@the_dataset_report.rpt" http://127.0.0.1:4321/export --output testout.pdf
```

## Server mode


1. http://localhost:4321/status
1. http://localhost:4321/export
   - Returns pdf as bytestream
   - Must be passed two post variables as byte arrays
     - reporttemplate
     - reportdata

# Security

CrystalCmd renders **whatever Crystal Reports template (`.rpt`) the caller uploads**. That
is by design, but it has important security consequences, because a `.rpt` can embed its own
database connections, SQL command objects, and references to external/UNC resources. Treat
the rendering service as something that runs **untrusted report definitions** and harden the
deployment accordingly.

## Treat the server/worker as untrusted-code execution

A malicious or compromised client can submit a template that tries to:

- connect to arbitrary databases or hosts reachable from the worker (SSRF / use of any
  ambient credentials),
- reference a UNC path (`\\attacker\share\...`) to make a Windows worker authenticate
  outbound over SMB and leak NetNTLM hashes,
- abuse `RecordSelectionFormula` / formula fields (Crystal formula injection).

Because any `.rpt` must be accepted, mitigate at the deployment boundary:

- Run the worker as a **low-privilege account**.
- Place it in an **isolated network segment** with an **egress firewall** that denies
  outbound traffic except to data sources you explicitly allow. **Block outbound SMB
  (445/139).**
- Only expose the API to trusted callers (authenticated, ideally also network-restricted).
- Where you control the report set, prefer an allow-list of known-good templates over
  accepting arbitrary uploads.

## Authentication and transport

- **Basic auth** credentials come from `Credentials:Username` / `Credentials:Password`.
  They ship **empty** — the server rejects all requests until you set them. The server
  **refuses to start** if they are set to the well-known defaults `user`/`password` (set
  `Security:AllowDefaultCredentials=true` only for local testing).
- **JWT** is enabled only when `Jwt:Key` is a real secret of **at least 32 bytes**; the
  shipped placeholder is ignored so it cannot be used to forge tokens. Use a unique secret.
- Basic credentials and bearer tokens are sent on every request. **Always use TLS.** Set
  `Security:RequireHttps=true` to force HSTS + HTTPS redirect when the server is exposed
  directly, or terminate TLS at a trusted reverse proxy (the server honours
  `X-Forwarded-Proto`/`X-Forwarded-For`).

## Polling handles

The id returned by `POST /export/poll` and `POST /analyzer/poll` is an opaque handle. When
a signing key is configured (`Security:PollTokenKey`, falling back to `Jwt:Key`) the handle
is bound to the authenticated caller via HMAC, so one principal cannot fetch another's
report by guessing/replaying the id. Set `Security:PollTokenKey` to a shared secret across
all instances in a multi-instance JWT deployment.

## Resource limits

- `Limits:MaxRequestBodyBytes` (default 100 MB) caps a single request body.
- GZip request bodies are decompressed with a hard cap (200 MB) to prevent decompression
  bombs.
- `Limits:SynchronousWaitSeconds` (default 30) is how long `/export` and `/analyzer` wait for
  a worker. A result that is not ready by then is answered with `504` and a message; use
  `/export/poll` or `/analyzer/poll` for work that takes longer.

## Java server

The reference Java server requires Basic auth on `/export`, reading expected credentials
from the `CRYSTALCMD_USERNAME` / `CRYSTALCMD_PASSWORD` environment variables (it rejects all
requests when they are unset). It is still a proof of concept — keep it behind an
authenticating, TLS-terminating reverse proxy and do not expose it directly.

# v2 reports API: tables of any size

`/export` and `/export/poll` send every table as CSV inside one JSON request, which the
server holds in memory and stores in the queue database. That caps a request at the server's
body limit (100 MB by default) and costs several copies of the data on the way. They keep
working but are deprecated: their responses carry `Deprecation: true` and a
`Link: </v2/reports>; rel="successor-version"` header, and the .NET client's `Report`
classes are marked `[Obsolete]`.

`/v2/reports` is built for tables of 10 GB and more:

- **Tables are [Apache Arrow](https://arrow.apache.org/) IPC streams**
  (`application/vnd.apache.arrow.stream`): typed, columnar, written and read a record batch
  at a time, with libraries for every common language (pyarrow, Arrow Java, arrow-js, Go…).
- **Each table is uploaded in segments**, each a complete Arrow stream, each its own
  request. A dropped connection costs one segment, not the whole upload, and no request is
  larger than a segment, so proxies with body limits are not a problem.
- **Nothing is held in memory or in the database.** Segments stream from the request
  straight into a shared file store; the queue row carries only their keys. The worker
  downloads them to its local disk, renders, and uploads the output, which is downloaded
  from the store with `Range` support.

## The calls

| Call | Body | Answer |
|---|---|---|
| `POST /v2/reports` | `multipart/form-data`: `request` (JSON, below) and `template` (the `.rpt`) | `201`, status with the report's `Id` handle |
| `PUT /v2/reports/{id}/tables/{table}/segments/{n}` | an Arrow IPC stream | `201`, the segment's size and columns |
| `PUT /v2/reports/{id}/subreports/{subreport}/tables/{table}/segments/{n}` | an Arrow IPC stream | as above |
| `DELETE /v2/reports/{id}/tables/{table}` (and the subreport form) | | `204`; upload the table again |
| `POST /v2/reports/{id}/submit` | | `202`, status; `X-CrystalCmd-Backend` names the backend |
| `GET /v2/reports/{id}` | | status: `Uploading`, `Pending`, `Processing`, `Completed`, `Failed` or `Expired` |
| `GET /v2/reports/{id}/output` | | the rendered file; `Range` honoured; `409` with the status until it is done |
| `DELETE /v2/reports/{id}` | | `204` |

Segments are numbered from 0 with none skipped, and every segment of a table has the same
columns; submit refuses anything else and says which. A table is named as in v1: by its name
in the template, or by its index there, counted from 0. (The RptEngine worker counts from 1
when the request pushes no table `0`, looking at the main report and each subreport
separately.) A body that is not an Arrow stream, is the Arrow *file* format, or has a column
a report cannot bind (lists, structs, maps) is refused when it
arrives, naming the column. Supported column types: strings (and dictionary-encoded
strings), booleans, 8–64-bit integers, float, double, decimal, timestamps (zoned ones read as
UTC), dates, times and binary.

The `request` part holds everything a v1 `Data` did apart from its tables:

```json
{
  "ExportAs": "PDF",
  "Backend": "Auto",
  "Parameters": { "MyParameter": "value" },
  "SubReportParameters": [ { "ReportName": "Sub.rpt", "Parameters": { "P": 1 } } ],
  "EmptyTables": [ "Customer" ],
  "EmptySubReportTables": [ { "ReportName": "Sub.rpt", "TableName": "T" } ],
  "Suppress": {}, "Resize": {}, "FormulaFieldText": {}, "CanGrow": {}, "SortByField": {},
  "ObjectText": {}, "MoveObjectPosition": [], "RecordSelectionFormula": null, "TraceId": "abc"
}
```

## The .NET client

```cs
using var client = new ReportV2Client("https://crystalcmd.example.com", bearerToken);
using var template = File.OpenRead("orders.rpt");
using var output = File.Create("orders.pdf");
using var orders = command.ExecuteReader();          // streamed: never all in memory

await client.ExportAsync(template, new ReportRequestV2 { ExportAs = ExportTypes.PDF },
    new ReportTables()
        .Add("Orders", TableData.From(orders))       // a data reader,
        .Add("Customer", TableData.From(customers))  // a DataTable, objects, or an Arrow stream
        .AddSubReport("Sub.rpt", "Lines", TableData.FromArrowStream(arrowFile)),
    output);
```

`ExportAsync` creates, uploads, submits, waits, downloads and deletes. The steps are also
public (`CreateAsync`, `UploadTableAsync`, `SubmitAsync`, `WaitForCompletionAsync`,
`DownloadAsync`, `DeleteAsync`). Tables are cut into segments of `SegmentBytes` (256 MB by
default), each written to `SpoolDirectory` and uploaded while the next is written; each is
retried on its own. Downloads resume with `Range` after a dropped connection.

## The file store

The API instances and every worker must share one store, named by the same two settings
everywhere:

| | API and RptEngine worker | Crystal worker (`appsettings__` env or `App.config`) |
|---|---|---|
| Provider | `Storage:Provider` (`Storage__Provider`) | `StorageProvider` |
| Connection | `Storage:ConnectionString` | `StorageConnectionString` |

- **`s3`**: AWS S3 or any S3-compatible store (RustFS, MinIO, Ceph…):
  `endpoint=s3.us-east-1.amazonaws.com;bucket=crystalcmd;accesskey=…;secretkey=…;region=us-east-1;pathstyle=false`.
  Optional `secure=false`, `partsizemb=16` (the memory one upload holds; 10,000 parts × it
  caps one segment), `downloadchunkmb=64`, `createbucket=true`. Raw SigV4 over HttpClient, no SDK.
- **`sftp`**: `host=files;port=22;username=crystalcmd;privatekeypath=/keys/id_ed25519;root=/srv/crystalcmd;hostkeysha256=SHA256:…`
  (or `password=…`). The host key must be pinned with `hostkeysha256`, as `ssh-keygen -lf`
  prints it; `allowanyhostkey=true` is for testing only. `maxconnections=4` sessions are pooled.
- **`filesystem`** (the default): `root=/mnt/crystalcmd`. A local folder for one machine, or
  an NFS/SMB share every process mounts. Unset, it is a folder under the temp directory,
  which only works when the API and the workers share a machine and a user.

Other settings: `Storage:MaxSegmentBytes` (8 GiB), `Storage:MaxReportBytes` (64 GiB, all of
a report's tables, refused with `413` as soon as a segment would exceed it; it is a limit per
report, not per user or for the store as a whole), `Storage:RetentionHours` (24: a report untouched this long, and not
pending or rendering, is removed). On S3, add a lifecycle rule on `reports/` as well, expiring
objects and aborting incomplete multipart uploads.

## Running it highly available

- **API instances are stateless.** Any instance can take any call in a report's life: the
  state is in the queue database and the file store. Use PostgreSQL or SQL Server for the
  queue (SQLite is one machine only), and give every instance the same
  `Security:PollTokenKey` (or `Jwt:Key`), which signs report handles.
- **Workers can run anywhere** that reaches the database and the store. A worker downloads
  a report's tables to its working folder before rendering, so size its local disk for the
  largest report's data (on Kubernetes, `ephemeral-storage` or an `emptyDir`).
- **Long renders keep their claim.** While it renders, a worker renews its lease on an item
  every third of `WorkQueue:LeaseMinutes` (60 by default), so a long report is not taken by a
  second worker; a worker whose lease did lapse cannot overwrite the result of the one that
  took over. This holds for v1 requests too.
- **Proxies must stream request bodies.** With ingress-nginx:
  `nginx.ingress.kubernetes.io/proxy-body-size: "0"`,
  `nginx.ingress.kubernetes.io/proxy-request-buffering: "off"`, and
  `proxy-read-timeout` / `proxy-send-timeout` long enough for one segment.
- **Memory to render.** Upload, storage and download are bounded whatever the size; the
  render is not. The Crystal runtime and RptEngine both hold a report's rows in memory while
  they render it, so a worker needs memory in proportion to the rows it renders.
  Majorsilence.Crystal is removing its extra copies of the data
  ([majorsilence.crystal#43](https://github.com/majorsilence/majorsilence.crystal/issues/43)–46,
  [Reporting#706](https://github.com/majorsilence/Reporting/issues/706)–708).

# Health and metrics

The server and the RptEngine worker answer probes with ASP.NET Core health checks and export
metrics with OpenTelemetry. Every endpoint is anonymous and returns only a status.

| Endpoint | Server | RptEngine worker |
|---|---|---|
| `GET /healthz/live` | 200 while the process runs. Checks nothing. | The same. |
| `GET /healthz/ready`, `GET /healthz` | 200 when the queue database answered the last background sample, 503 when it did not or the sample is stale. | 200 when the bundled sample rendered to a PDF on the last check and every queue loop is running, 503 otherwise. |
| `GET /metrics` | On `Metrics__Port` only. | On `Metrics__Port` only. |
| Port | The server's own (`ASPNETCORE_URLS`). | `Health__Port`. Unset, the worker listens on nothing. |

Point a liveness probe at `/healthz/live` and a readiness probe at `/healthz/ready`. Liveness
never checks a dependency: restarting a process because its database is down does not bring
the database back. A probe never waits on the database or a render either; it reads the last
background result. The server samples the queue every `Health__QueueSampleSeconds` (15 by
default), and the worker renders its sample every minute.

**Metrics.** Set `Metrics__Port` (9464 is the usual Prometheus exporter port) and the process
serves `/metrics` there, ahead of authentication, and nowhere else. Keep that port off any
ingress and open only to Prometheus. The worker binds the port itself. The server has to be
told to listen on it as well, for example `ASPNETCORE_URLS=http://+:5000;http://+:9464`, and
logs a warning when it is not. Unset, nothing is exported.

| Metric | Labels | Recorded by |
|---|---|---|
| `crystalcmd_reports_routed_total` | `backend`, `kind` | The server: each request it puts on a backend's queue. |
| `crystalcmd_renders_total` | `backend`, `kind` (`export` or `analysis`), `outcome` (`success` or `failure`) | A worker: each queue item it renders or analyses. |
| `crystalcmd_render_duration_seconds` | As above. | A worker: how long each took, as a histogram. |
| `crystalcmd_queue_depth` | `channel`, `status` (`pending` or `processing`) | The server: the last queue sample. |

ASP.NET Core's request metrics (`http_server_request_duration_seconds`), Kestrel's and the
runtime's (`dotnet_*`) are exported too. All of CrystalCmd's are on the `Majorsilence.CrystalCmd`
meter, so `dotnet-counters` can read them as well. The Crystal worker (.NET Framework) records
its renders on the same meter but does not export them yet; its requests show in the server's
`crystalcmd_reports_routed_total` and `crystalcmd_queue_depth`.

# Postman Collection

[Majorsilence.CrystalCMD.postman_collection.json](Majorsilence.CrystalCMD.postman_collection.json)

# Dotnet

Use this project to generate test data from c# program

See [Crystal Reports, Developer for Visual Studio Downloads](https://help.sap.com/docs/SUPPORT_CONTENT/crystalreports/3354091173.html).

- Download the Crystal Reports .net runtime from: [https://origin.softwaredownloads.sap.com/public/site/index.html](https://origin.softwaredownloads.sap.com/public/site/index.html)
  - CR for Visual Studio SP35 CR Runtime 64-bit
  - CR for Visual Studio SP35 CR Runtime 32-bit

- Majorsilence.CrystalCmd.NetframeworkConsoleServer
    - a net48 embedio based console app/webserver
    - can be run on Linux using wine


See the [dotnet/Readme.md](https://github.com/majorsilence/CrystalCmd/tree/main/dotnet) file for more info..

```mermaid
flowchart TD
    subgraph "Client Applications"
        A[".NET Application"] --> C["Majorsilence.CrystalCMD.Client"]
        B["Mac/Linux/Windows/iOS/Android Applications"] --> C
    end

    subgraph "Server"
        D["ASP.NET Core 10 Web Services Majorsilence.CrystalCmd.Server"]
    end

    subgraph "Worker"
        E[".NET 4.8 Worker Process Majorsilence.CrystalCmd.Console"]
    end

    J["WorkQueue Database"]

    C --> D
    D -- "Save report / enqueue job" --> J
    E -- "Poll / read job" --> J
    J -- "Job data" --> E

    subgraph "Processing"
        E --> G["Crystal Reports Engine"]
        G --> H["Generate PDF"]
        H -- "Save PDF to workqueue" --> J
    end

    D -- "Make PDF available to client" --> C
    C --> I["Client receives PDF"]

    classDef client fill:#d1f0ff,stroke:#333,stroke-width:1px
    classDef server fill:#ffe6cc,stroke:#333,stroke-width:1px
    classDef process fill:#e6ffcc,stroke:#333,stroke-width:1px

    class A,B,C client
    class D,E,J server
    class G,H,I process
```


# Alternative backend (preview)

CrystalCmd can render with [Majorsilence.Crystal](https://github.com/majorsilence/majorsilence.crystal)
instead of the SAP Crystal Reports runtime. Majorsilence.Crystal reads `.rpt` templates
itself and renders them with [Majorsilence Reporting](https://github.com/majorsilence/Reporting).
It runs in its own worker, `Majorsilence.CrystalCmd.RptEngineWorker`, which needs .NET 10
and nothing else: no SAP runtime and no Wine, on Windows or Linux.

It is opt-in. A deployment that changes nothing keeps rendering every request with Crystal.

## How it fits

Both workers read the same work-queue database. The server puts each request on one of two
pairs of channels: `crystal-reports` and `crystal-analyzer` for the Crystal worker, or
`rptengine-reports` and `rptengine-analyzer` for the new one. The endpoints and the request
format stay the same, apart from one optional field.

## Which backend renders a request

Three inputs decide, in this order:

1. **The request's own `Backend` field**: `Crystal`, `RptEngine` or `Auto`. In JSON it is
   `"Backend": "Auto"`; with the .NET client, `data.Backend = RenderBackend.Auto`.
2. **The server's default**, the setting `Routing:DefaultBackend` (environment variable
   `Routing__DefaultBackend`). It takes the same three values and is `Crystal` when unset.
3. **For `Auto`, the serviceable rule.** The server parses the template when the request
   arrives and sends it to the new worker only if the rule accepts it. Anything else goes
   to the Crystal worker.

A request that asks for `RptEngine` and fails the rule is refused with HTTP 400, naming every
reason. It is never rendered wrong or sent somewhere else. The server logs each routing
decision and its reason.

Analysis requests (`/analyzer`) have only a template and render nothing. When the server's
default is `RptEngine`, the new worker analyzes every template it can parse, so a caller can
ask which tables a report reads and then push them. `Auto` applies the rule to the template
alone, and sends one that reads several tables to the Crystal worker.

## The serviceable rule

The new worker takes a request only when all of these hold:

- A report that reads several tables is taken only when the request pushes a table (or an
  empty table) for each, by name: the worker joins them with the links the template
  records. The refusal names the tables that are missing. The Crystal worker fails such a
  report too, as it then tries to log on to the template's database. A report that reads one
  table takes a single pushed table as its data, whatever its name.
- The same goes for each subreport the request pushes a table to. A table for a subreport
  the template does not have is not counted: the worker skips it and logs a warning. The one
  exception is a template with a single subreport that has a table of that name: the table
  goes to it, with a warning. The same table pushed under `Name` and `Name.rpt` is one table.
- The report has no cross-tab and no chart, including inside subreports.
- The export type is `PDF`, `CSV`, `Excel`, `ExcelDataOnly` or `RichText`.
- The template parses.

## What differs from the Crystal worker

- **Excel is `.xlsx`**, for both `Excel` and `ExcelDataOnly`. The Crystal runtime writes `.xls`.
- **No `CrystalReport`, `TEXT` or `WordDoc` export.** `CrystalReport` returns the template
  itself, and the others have no equivalent. `RichText` is the nearest to `WordDoc`, and
  Word opens it.
- **Data is pushed only.** The engine never opens the database connection a template
  names. It renders from the tables in the request, and a template given none renders with
  no rows.
- **Subreport names.** Crystal finds a subreport only by its exact name. This worker also
  accepts it without regard to case or to `.rpt`. A table pushed under both forms prints
  once, from the push whose name is exact.
- **A subreport given no tables prints no rows.** Crystal fails the whole report, unless the
  subreport is suppressed.
- **One sort field.** `SortByField` applies its first entry, since the report has one
  primary sort. The worker logs a warning for the rest.
- **Fonts.** On Linux, Arial, Times New Roman and Courier New are drawn in the
  metric-compatible Liberation fonts. Text wraps and paginates as with the Microsoft
  fonts, but the glyphs differ. [dotnet/docker/Readme.md](dotnet/docker/Readme.md) has the
  measurement.
- **Culture.** Dates and numbers format in the worker's culture, as they do in Crystal.
  Run it in the culture of the Crystal host, with `LANG` on Linux.
- **Paper.** A template that prints on its printer's default paper is laid out on the page
  it was designed on, where Crystal uses the printer's paper.

**Fidelity is measured, not guaranteed.** The acceptance tests render CrystalCmd's sample
scenarios through both workers and compare the pages:

```bash
dotnet test dotnet/Majorsilence.CrystalCmd.NetFrameworkServer/Majorsilence.CrystalCmd.ClientTests -f net10.0 --filter Category=Acceptance
```

Each scenario's recorded agreement is in `AcceptanceTests.cs`, with what keeps it there.
Try your own templates with `Backend` set on a few requests before changing the default.

## Deploying it

1. **Get the worker.** Use the container image
   (`dotnet/docker/Dockerfile.crystalcmd.rptengine.workeronly`; see
   [dotnet/docker/Readme.md](dotnet/docker/Readme.md)) or the release zip for your
   platform, `Majorsilence.CrystalCmd.RptEngineWorker-win-x64-<version>.zip` or
   `-linux-x64-`. The zips need the ASP.NET Core 10 runtime, which its health and metrics
   listener runs on (on Windows, the .NET Hosting Bundle has it).
2. **Point it at the server's queue.** Use the same settings and database as the server,
   in `appsettings.json` or the environment: `WorkQueue__SqlType` (`sqlite`, `mssql` or
   `psql`) and `WorkQueue__SqlConnection`. `Worker__ReportsChannel` and
   `Worker__AnalyzerChannel` change its channels, which you should not need to do.
3. **Run it.** Use `dotnet Majorsilence.CrystalCmd.RptEngineWorker.dll`, or the `.exe` on
   Windows. Every minute it renders a bundled sample and logs `HealthCheckTask: IsHealthy = True`.
   After repeated failures it exits, so run it under something that restarts it: a service
   manager, systemd, or a container restart policy. Set `Health__Port` for its probes and
   `Metrics__Port` for `/metrics` ([Health and metrics](#health-and-metrics)); the container
   image sets them to 8080 and 9464.
4. **Send requests to it.** Set `Backend` on a request, or set `Routing__DefaultBackend` on
   the server to `Auto` to send it everything it can serve. Keep the Crystal worker running
   for the rest, unless every request is known to pass the rule.

## Testing reports in another repository

The `Majorsilence.CrystalCmd.Testcontainers` package starts the API and this worker in
containers from a .NET integration test. See
[its readme](dotnet/Majorsilence.CrystalCmd.NetFrameworkServer/Majorsilence.CrystalCmd.Testcontainers/README.md).

# Crystal report examples

https://wiki.scn.sap.com/wiki/display/BOBJ/Crystal+Reports+Java++SDK+Samples#CrystalReportsJavaSDKSamples-Database


# Java

Basic info on the java version.   

## command line mode

CrystalCmd upports running as a command line tool. Pass in path to report, data, and output fileand a pdf is generated.

```bash
java -jar CrystalCmd.jar -reportpath "/path/to/report.rpt" -datafile "/path/to/data.json" -outpath "/path/to/generated/file.pdf"
```

example 2

```bash
java -jar CrystalCmd.jar -reportpath "/home/peter/Projects/CrystalCmd/the_dataset_report.rpt" -datafile "/home/peter/Projects/CrystalCmd/test.json" -outpath "/home/peter/Projects/CrystalCmd/java/CrystalCmd/build/output.pdf"
```



## Run the server

CrystalCmd supports running in server mode. If you run it with no command line arguments it
starts a web server listening on port 4321. There are two end points that can be called.


```bash
java -jar CrystalCmd.jar
```

Call the server.

```bash
curl -u "username:password" -F "reporttemplate=@the_dataset_report.rpt" -F "reportdata=@test.json" http://localhost:4321/export > myoutputfile.pdf
```

### Example using docker

```bash
docker run -p 2005:4321 -t majorsilence/crystalcmd
```

Or run it as a daemon.

```bash
docker run -p 2005:4321 -d majorsilence/crystalcmd
```

Now check the status in your browser:

- http://localhost:2005/status

### Example of using the installed snap

install

```bash
snap install ./java/CrystalCmd/build/CrystalCmd.snap --force-dangerous --classic
```

run

```bash
crystalcmd -reportpath "/home/peter/Projects/CrystalWrapper/the_dataset_report.rpt" -datafile "/home/peter/Projects/CrystalWrapper/test.json" -outpath "/home/peter/Projects/CrystalWrapper/Java/build/output.pdf"
```

# Building Snaps

```bash
sudo ./build_snap.sh
```

## dev setup

```bash
sudo apt-get install openjdk-11-jdk
```

### Eclipse

Download [eclipse java edition](http://www.eclipse.org/downloads/eclipse-packages/).

Setup eclipse with [crystal references](https://archive.sap.com/documents/docs/DOC-29757).

Import java/CrystalCmd folder as ecplise project (Eclipse -> File -> Open Projects from File System).

### IntelliJ

Download [intelliJ community edition](https://www.jetbrains.com/idea/).

## Runtime setup

```bash
sudo apt-get install openjdk-11-jre
```

## Export Jar

- Eclipse -> File -> Export -> Java -> Runnable Jar File

Package required libraries into generated JAR

output as "CrystalCmd.jar" in folder ./CrystalCmd/java/CrystalCmd/build

# Crystal reports Eclipse JAR library downloads

https://origin.softwaredownloads.sap.com/public/site/index.html

# OpenJDK PDF Export Problem, fonts

https://answers.sap.com/questions/676449/nullpointerexception-in-opentypefontmanager.html?childToView=708783&answerPublished=true#answer-708783

> After some experimentation, a workaround was to create the fonts folder in the AdoptOpenJDK JRE (jre\lib\fonts) and copy a single font file from the **Linux msttcorefonts** mentioned above into the newly created fonts folder. My document uses all Arial font, but it doesn't seem to matter what font file is in the fonts folder. I copied Webdings.ttf. The file does have to be a real font file. I tried making a dummy text file and rename it to Webdings.ttf, but the NPE occurred with the dummy font file.
>
> Once a real font is copied to jre\lib\fonts, The PDF is created just fine with the Arial font embedded. It seems that there just has to be a one real font at jre\lib\fonts to get started, and then crjava/AdoptOpenJDK will eventually use fontconfig to find the correct Windows font.

Copy a file from

## Windows Example:

Copy a file to **C:\Users\[UserName]\.jdks\openjdk-16.0.1\lib\fonts** from **C:\Windows\Fonts**.

## Mac Example

copy '/System/Library/Fonts' into '/Users/[UserName]]/Library/Java/JavaVirtualMachines/[JavaVersion]/Contents/Home/lib/fonts'

## Linux Example:

```bash
# try the ubuntu or fedora way first
# https://answers.sap.com/questions/676449/nullpointerexception-in-opentypefontmanager.html
apk add --no-cache msttcorefonts-installer && update-ms-fonts && fc-cache -f && ln -s /usr/share/fonts/truetype/msttcorefonts /usr/lib/jvm/default-jvm/jre/lib/fonts
```

# ubuntu

```bash
apt install fonts-dejavu fontconfig msttcorefonts-installer && update-ms-fonts && fc-cache -f
ln -s /usr/share/fonts/truetype/msttcorefonts /usr/lib/jvm/java-1.11.0-openjdk-amd64/lib/fonts
```

# fedora

dnf install fontconfig dejavu-sans-fonts dejavu-serif-fonts


# Alternatives

- [CrystalReportsRunner](https://github.com/gerardo-lijs/CrystalReportsRunner)
- [SAP Crystal Server](https://www.sap.com/canada/products/technology-platform/crystal-server.html)
- [RptToXml](https://github.com/ajryan/RptToXml)

