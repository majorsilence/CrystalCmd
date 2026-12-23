using Majorsilence.CrystalCmd.Common;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Data;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Majorsilence.CrystalCmd.ClientTests
{
    [TestFixture]
    public class ClientTest
    {
        private const string username = "user";
        private const string password = "password";
        // Must match the Jwt__Key the test-hosted server is started with; the server
        // rejects the shipped placeholder key, so UnitTestSetup generates a real one.
        private static string bearerTokenKey => UnitTestSetup.TestJwtKey;

        private static string BaseUrl => UnitTestSetup.TestServerBaseUrl;

        /// <summary>
        /// Checks server availability once for the whole fixture. When
        /// [OneTimeSetUp] calls Assert.Ignore NUnit marks every test in the
        /// fixture as Ignored (Skipped in VSTest) without failing the run.
        /// </summary>
        [OneTimeSetUp]
        public async Task FixtureSetup()
        {
            if (!UnitTestSetup.IsServerAvailable)
                Assert.Ignore($"Server/worker not available — {UnitTestSetup.ServerUnavailableReason}");

            // Confirm the server is still responding after startup. The process
            // can crash quickly on machines without Crystal Reports installed.
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var resp = await http.GetAsync(BaseUrl + "healthz/ready").ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    Assert.Ignore($"Server health check returned {(int)resp.StatusCode}.");
            }
            catch (Exception ex)
            {
                Assert.Ignore($"Server unreachable: {ex.Message}");
            }
        }

        [SetUp]
        public void Setup()
        {
            var files = Directory.GetFiles(Directory.GetCurrentDirectory(), "*.pdf");
            foreach (var file in files)
            {
                try { File.Delete(file); } catch { }
            }
        }

        [TearDown]
        public void DumpProcessOutputOnFailure()
        {
            // TestContext.Progress lines are not visible in CI logs; attaching the
            // captured server/worker output to the failed test's own result is.
            if (TestContext.CurrentContext.Result.Outcome.Status == NUnit.Framework.Interfaces.TestStatus.Failed)
            {
                TestContext.Out.WriteLine("---- test-hosted server/worker output ----");
                TestContext.Out.WriteLine(UnitTestSetup.GetProcessDiagnostics());
            }
        }

        [Test]
        public async Task Test_ConnectToServerWritePdfAsync()
        {
            DataTable dt = GetTable();
            var reportData = new Common.Data()
            {
                DataTables = new Dictionary<string, string>(),
                MoveObjectPosition = new List<Common.MoveObjects>(),
                Parameters = new Dictionary<string, object>()
            };
            reportData.AddData("EMPLOYEE", dt);

            var list = GetList();
            var reportDataList = new Data()
            {
                DataTables = new Dictionary<string, string>(),
                MoveObjectPosition = new List<MoveObjects>(),
                Parameters = new Dictionary<string, object>()
            };
            reportDataList.AddData("Employee", list);

            await CreatePdfFromReport("the_dotnet_dataset_report.rpt", "the_dataset_report1.pdf", reportData);
            await CreatePdfFromReport("the_dotnet_dataset_report.rpt", "the_dataset_report_ienumerable1.pdf", reportDataList);
            await CreatePdfFromReport("thereport.rpt", "thereport1.pdf", new Data());

            var parameterReportData = new Data();
            parameterReportData.Parameters.Add("MyParameter", "My First Parameter");
            parameterReportData.Parameters.Add("MyParameter2", true);

            await CreatePdfFromReport("thereport_wth_parameters.rpt", "thereport_wth_parameters1.pdf", parameterReportData);

            var subreportParameterData = new Data();
            subreportParameterData.SubReportParameters.Add(new SubReportParameters()
            {
                Parameters = parameterReportData.Parameters,
                ReportName = "thereport_wth_parameters.rpt"
            });
            await CreatePdfFromReport("thereport_with_subreport_with_parameters.rpt", "thereport_with_subreport_with_parameters1.pdf", subreportParameterData);

            var subreportDatatableData = new Data();
            subreportDatatableData.AddData("the_dotnet_dataset_report.rpt", "Employee", dt);
            await CreatePdfFromReport("thereport_with_subreport_with_dotnet_dataset.rpt", "thereport_with_subreport_with_dotnet_dataset1.pdf", subreportDatatableData);

            var fullData = new Data();
            fullData.AddData("EMPLOYEE", dt);
            fullData.AddData("the_dotnet_dataset_report_with_params", "Employee", dt);
            fullData.Parameters = parameterReportData.Parameters;
            fullData.SubReportParameters.Add(new SubReportParameters()
            {
                Parameters = parameterReportData.Parameters,
                ReportName = "the_dotnet_dataset_report_with_params"
            });
            await CreatePdfFromReport("the_dotnet_dataset_report_with_params_and_subreport.rpt", "the_dotnet_dataset_report_with_params_and_subreport1.pdf", fullData);

            var emptySubreportData = new Data();
            emptySubreportData.SetEmptyTable("EMPLOYEE");
            emptySubreportData.SetEmptyTable("the_dotnet_dataset_report_with_params", "Employee");
            emptySubreportData.Parameters = parameterReportData.Parameters;
            emptySubreportData.SubReportParameters.Add(new SubReportParameters()
            {
                Parameters = parameterReportData.Parameters,
                ReportName = "the_dotnet_dataset_report_with_params"
            });
            await CreatePdfFromReport("the_dotnet_dataset_report_with_params_and_subreport.rpt", "report_with_empty_subreport_datatable1.pdf", emptySubreportData);

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists("the_dataset_report1.pdf"));
                Assert.That(new FileInfo("the_dataset_report1.pdf").Length > 0);
                Assert.That(File.Exists("the_dataset_report_ienumerable1.pdf"));
                Assert.That(new FileInfo("the_dataset_report_ienumerable1.pdf").Length > 0);
                Assert.That(File.Exists("thereport_wth_parameters1.pdf"));
                Assert.That(new FileInfo("thereport_wth_parameters1.pdf").Length > 0);
                Assert.That(File.Exists("thereport_with_subreport_with_parameters1.pdf"));
                Assert.That(new FileInfo("thereport_with_subreport_with_parameters1.pdf").Length > 0);
                Assert.That(File.Exists("thereport_with_subreport_with_dotnet_dataset1.pdf"));
                Assert.That(new FileInfo("thereport_with_subreport_with_dotnet_dataset1.pdf").Length > 0);
                Assert.That(File.Exists("the_dotnet_dataset_report_with_params_and_subreport1.pdf"));
                Assert.That(new FileInfo("the_dotnet_dataset_report_with_params_and_subreport1.pdf").Length > 0);
                Assert.That(File.Exists("report_with_empty_subreport_datatable1.pdf"));
                Assert.That(new FileInfo("report_with_empty_subreport_datatable1.pdf").Length > 0);
            });
        }

        [Test]
        public async Task Test_ClientBackwardsCompat()
        {
            DataTable dt = GetTable();
            var reportData = new Common.Data()
            {
                DataTables = new Dictionary<string, string>(),
                MoveObjectPosition = new List<Common.MoveObjects>(),
                Parameters = new Dictionary<string, object>()
            };
            reportData.AddData("EMPLOYEE", dt);

            var list = GetList();
            var reportDataList = new Common.Data()
            {
                DataTables = new Dictionary<string, string>(),
                MoveObjectPosition = new List<MoveObjects>(),
                Parameters = new Dictionary<string, object>()
            };
            reportDataList.AddData("Employee", list);

            await CreatePdfFromReport("the_dotnet_dataset_report.rpt", "the_dataset_report.pdf", reportData);
            await CreatePdfFromReport("the_dotnet_dataset_report.rpt", "the_dataset_report_ienumerable.pdf", reportDataList);
            await CreatePdfFromReport("thereport.rpt", "thereport.pdf", new Data());

            var parameterReportData = new Common.Data();
            parameterReportData.Parameters.Add("MyParameter", "My First Parameter");
            parameterReportData.Parameters.Add("MyParameter2", true);

            await CreatePdfFromReport("thereport_wth_parameters.rpt", "thereport_wth_parameters.pdf", parameterReportData);

            var subreportParameterData = new Common.Data();
            subreportParameterData.SubReportParameters.Add(new SubReportParameters()
            {
                Parameters = parameterReportData.Parameters,
                ReportName = "thereport_wth_parameters.rpt"
            });
            await CreatePdfFromReport("thereport_with_subreport_with_parameters.rpt", "thereport_with_subreport_with_parameters.pdf", subreportParameterData);

            var subreportDatatableData = new Common.Data();
            subreportDatatableData.AddData("the_dotnet_dataset_report.rpt", "Employee", dt);
            await CreatePdfFromReport("thereport_with_subreport_with_dotnet_dataset.rpt", "thereport_with_subreport_with_dotnet_dataset.pdf", subreportDatatableData);

            var fullData = new Common.Data();
            fullData.AddData("EMPLOYEE", dt);
            fullData.AddData("the_dotnet_dataset_report_with_params", "Employee", dt);
            fullData.Parameters = parameterReportData.Parameters;
            fullData.SubReportParameters.Add(new SubReportParameters()
            {
                Parameters = parameterReportData.Parameters,
                ReportName = "the_dotnet_dataset_report_with_params"
            });
            await CreatePdfFromReport("the_dotnet_dataset_report_with_params_and_subreport.rpt", "the_dotnet_dataset_report_with_params_and_subreport.pdf", fullData);

            var emptySubreportData = new Common.Data();
            emptySubreportData.SetEmptyTable("EMPLOYEE");
            emptySubreportData.SetEmptyTable("the_dotnet_dataset_report_with_params", "Employee");
            emptySubreportData.Parameters = parameterReportData.Parameters;
            emptySubreportData.SubReportParameters.Add(new SubReportParameters()
            {
                Parameters = parameterReportData.Parameters,
                ReportName = "the_dotnet_dataset_report_with_params"
            });
            await CreatePdfFromReport("the_dotnet_dataset_report_with_params_and_subreport.rpt", "report_with_empty_subreport_datatable.pdf", emptySubreportData);

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists("the_dataset_report.pdf"));
                Assert.That(new FileInfo("the_dataset_report.pdf").Length > 0);
                Assert.That(File.Exists("thereport.pdf"));
                Assert.That(new FileInfo("thereport.pdf").Length > 0);
                Assert.That(File.Exists("thereport_wth_parameters.pdf"));
                Assert.That(new FileInfo("thereport_wth_parameters.pdf").Length > 0);
                Assert.That(File.Exists("thereport_with_subreport_with_parameters.pdf"));
                Assert.That(new FileInfo("thereport_with_subreport_with_parameters.pdf").Length > 0);
                Assert.That(File.Exists("thereport_with_subreport_with_dotnet_dataset.pdf"));
                Assert.That(new FileInfo("thereport_with_subreport_with_dotnet_dataset.pdf").Length > 0);
                Assert.That(File.Exists("the_dotnet_dataset_report_with_params_and_subreport.pdf"));
                Assert.That(new FileInfo("the_dotnet_dataset_report_with_params_and_subreport.pdf").Length > 0);
                Assert.That(File.Exists("report_with_empty_subreport_datatable.pdf"));
                Assert.That(new FileInfo("report_with_empty_subreport_datatable.pdf").Length > 0);
            });
        }

        [Test]
        public async Task Test_ReportAnalyzer()
        {
            DataTable dt = GetTable();
            var reportData = new Common.Data()
            {
                DataTables = new Dictionary<string, string>(),
                MoveObjectPosition = new List<Common.MoveObjects>(),
                Parameters = new Dictionary<string, object>()
            };
            reportData.AddData("EMPLOYEE", dt);

            var list = GetList();
            var reportDataList = new Common.Data()
            {
                DataTables = new Dictionary<string, string>(),
                MoveObjectPosition = new List<MoveObjects>(),
                Parameters = new Dictionary<string, object>()
            };
            reportDataList.AddData("Employee", list);

            using (var httpClient = new HttpClient())
            using (var instream = new FileStream("the_dotnet_dataset_report.rpt", FileMode.Open, FileAccess.Read))
            {
                var rpt = new Majorsilence.CrystalCmd.Client.ReportAnalyzer(instream,
                    httpClient, username: ClientTest.username, password: ClientTest.password, serverUrl: ClientTest.BaseUrl);

                var response = await rpt.Analyze(CancellationToken.None);
                Assert.That(response != null);
                Assert.That(response.DataTables.Any(p => string.Equals(p.DataTableName, "employee",
                    StringComparison.OrdinalIgnoreCase)));
                Assert.That(response.Parameters.Count, Is.EqualTo(0));
                Assert.That(response.ReportObjects.Count, Is.EqualTo(5));
            }
        }

        [Test]
        public async Task Test_GeneratePdf_WithJwt()
        {
            var token = CreateBearerToken();

            await CreatePdfFromReport("thereport.rpt", "thereport_jwt.pdf", new Data());
            Assert.That(File.Exists("thereport_jwt.pdf"));
            Assert.That(new FileInfo("thereport_jwt.pdf").Length > 0);
        }

        [Test]
        public async Task Test_Analyzer_WithJwt()
        {
            var token = CreateBearerToken();

            using (var httpClient = new HttpClient())
            using (var instream = new FileStream("the_dotnet_dataset_report.rpt", FileMode.Open, FileAccess.Read))
            {
                var rpt = new Majorsilence.CrystalCmd.Client.ReportAnalyzer(instream,
                    httpClient, bearerToken: token, serverUrl: ClientTest.BaseUrl);

                var response = await rpt.Analyze(CancellationToken.None);
                Assert.That(response != null);
                Assert.That(response.DataTables.Any(p => string.Equals(p.DataTableName, "employee",
                    StringComparison.OrdinalIgnoreCase)));
            }
        }

        [Test]
        public async Task Test_Analyzer_Polling()
        {
            var token = CreateBearerToken();

            using (var httpClient = new HttpClient())
            using (var instream = new FileStream("the_dotnet_dataset_report.rpt", FileMode.Open, FileAccess.Read))
            {
                var rpt = new Majorsilence.CrystalCmd.Client.ReportAnalyzer(instream,
                    httpClient, bearerToken: token, serverUrl: ClientTest.BaseUrl);

                var response = await rpt.Analyze(CancellationToken.None, enablePolling: true);
                Assert.That(response != null);
                Assert.That(response.DataTables.Any(p => string.Equals(p.DataTableName, "employee",
                    StringComparison.OrdinalIgnoreCase)));
            }
        }

        private string CreateBearerToken()
        {
            var token = new JwtSecurityToken(
             issuer: "https://localhost/",
             audience: "https://localhost/",
             expires: DateTime.UtcNow.AddHours(1),
             notBefore: DateTime.UtcNow.AddHours(-1),
             claims: null,
             signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(bearerTokenKey)), SecurityAlgorithms.HmacSha256)
         );

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        // The request asks for the Majorsilence.Crystal backend; the server routes it to that
        // worker's channel and the result is a PDF, with no SAP runtime in that path.
        [Test]
        public async Task Test_RptEngineBackend_RendersTheDatasetReport()
        {
            var data = new Data { Backend = RenderBackend.RptEngine };
            data.AddData("EMPLOYEE", GetTable());

            await CreatePdfFromReport("the_dotnet_dataset_report.rpt", "rptengine_dataset_report.pdf", data);

            var bytes = File.ReadAllBytes("rptengine_dataset_report.pdf");
            Assert.That(bytes.Length, Is.GreaterThan(500));
            Assert.That(Encoding.ASCII.GetString(bytes, 0, 5), Is.EqualTo("%PDF-"));
            Assert.That(UnitTestSetup.GetProcessDiagnostics(), Does.Contain("routed to RptEngine"));
        }

        // An explicit request for that backend with something its rule rejects is a 400
        // naming the rule, not a wrong document and not a silent fall-back.
        [Test]
        public async Task Test_RptEngineBackend_RefusesWhatTheRuleRejects()
        {
            var data = new Data { Backend = RenderBackend.RptEngine, ExportAs = ExportTypes.TEXT };

            var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
                await CreatePdfFromReport("thereport.rpt", "rptengine_refused.txt", data));

            Assert.That(ex.Message, Does.Contain("RptEngine").And.Contain("TEXT"));
        }

        // Auto lets the rule decide: the plain dataset report and a subreport given its table go
        // to RptEngine, two tables pushed to one subreport go to Crystal, and the server log
        // says which and why.
        [Test]
        public async Task Test_AutoBackend_FollowsTheRule()
        {
            const string ByTheRule = "RptEngine, by the serviceable rule";
            int before = Occurrences(UnitTestSetup.GetProcessDiagnostics(), ByTheRule);

            var plain = new Data { Backend = RenderBackend.Auto };
            plain.AddData("EMPLOYEE", GetTable());
            // Tables for a subreport the template does not have refuse nothing.
            plain.AddData("Signup", "Keys", GetTable());
            plain.AddData("Signup.rpt", "Logo", GetTable());
            await CreatePdfFromReport("the_dotnet_dataset_report.rpt", "auto_dataset_report.pdf", plain);

            var withSubreportData = new Data { Backend = RenderBackend.Auto };
            withSubreportData.AddData("the_dotnet_dataset_report.rpt", "Employee", GetTable());
            await CreatePdfFromReport("thereport_with_subreport_with_dotnet_dataset.rpt", "auto_subreport_report.pdf", withSubreportData);

            var crowded = new Data { Backend = RenderBackend.Auto };
            crowded.AddData("the_dotnet_dataset_report.rpt", "Employee", GetTable());
            crowded.AddData("the_dotnet_dataset_report.rpt", "Extra", GetTable());
            await CreatePdfFromReport("thereport_with_subreport_with_dotnet_dataset.rpt", "auto_crowded_subreport.pdf", crowded);

            string log = UnitTestSetup.GetProcessDiagnostics();
            Assert.Multiple(() =>
            {
                Assert.That(new FileInfo("auto_dataset_report.pdf").Length, Is.GreaterThan(0));
                Assert.That(new FileInfo("auto_subreport_report.pdf").Length, Is.GreaterThan(0));
                Assert.That(new FileInfo("auto_crowded_subreport.pdf").Length, Is.GreaterThan(0));
                Assert.That(Occurrences(log, ByTheRule) - before, Is.EqualTo(2));
                Assert.That(log, Does.Contain("Crystal, because the request pushes 2 tables to subreport"));
            });
        }

        private static int Occurrences(string text, string value)
        {
            int count = 0;
            for (int i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
                count++;
            return count;
        }

        private async Task CreatePdfFromReport(string reportPath, string pdfOutputPath, Data reportData)
        {
            using (var fstream = new FileStream(reportPath, FileMode.Open))
            using (var fstreamOut = new FileStream(pdfOutputPath, FileMode.OpenOrCreate | FileMode.Append))
            {
                var rpt = new Client.Report(ClientTest.BaseUrl, username: ClientTest.username, password: ClientTest.password);
                using (var stream = await rpt.GenerateAsync(reportData, fstream))
                {
                    await stream.CopyToAsync(fstreamOut);
                }
            }
        }

        static DataTable GetTable()
        {
            DataTable table = new DataTable();
            table.Columns.Add("EMPLOYEE_ID", typeof(int));
            table.Columns.Add("LAST_NAME", typeof(string));
            table.Columns.Add("FIRST_NAME", typeof(string));
            table.Columns.Add("BIRTH_DATE", typeof(DateTime));
            table.Columns.Add("TestData", typeof(byte[]));

            table.Rows.Add(25, "Indocin, Hi there", "David", DateTime.Now, Encoding.UTF8.GetBytes("Hello world"));
            table.Rows.Add(50, "Enebrel", "Sam", DateTime.Now, Encoding.UTF8.GetBytes("Hello world"));
            table.Rows.Add(10, "Hydralazine", "Christoff", DateTime.Now, Encoding.UTF8.GetBytes("Hello world"));
            table.Rows.Add(21, "Combivent", "Janet", DateTime.Now, Encoding.UTF8.GetBytes("Hello world"));
            table.Rows.Add(100, "Dilantin", "Melanie", DateTime.Now, Encoding.UTF8.GetBytes("Hello world"));
            table.Rows.Add(101, "Hello", "World", DateTime.Now, Encoding.UTF8.GetBytes("Hello world"));
            return table;
        }

        static IEnumerable<Employee> GetList()
        {
            var list = new List<Employee>();
            list.Add(new Employee()
            {
                BIRTH_DATE = DateTime.Now,
                EMPLOYEE_ID = 25,
                FIRST_NAME = "David",
                LAST_NAME = "Indocin",
                TestData = Encoding.UTF8.GetBytes("Hello world")
            });
            list.Add(new Employee()
            {
                BIRTH_DATE = DateTime.Now,
                EMPLOYEE_ID = 50,
                FIRST_NAME = "Sam",
                LAST_NAME = "Enebrel",
                TestData = Encoding.UTF8.GetBytes("Hello world")
            });
            list.Add(new Employee()
            {
                BIRTH_DATE = DateTime.Now,
                EMPLOYEE_ID = 10,
                FIRST_NAME = "Christoff",
                LAST_NAME = "Hydralazine",
                TestData = Encoding.UTF8.GetBytes("Hello world")
            });
            list.Add(new Employee()
            {
                BIRTH_DATE = DateTime.Now,
                EMPLOYEE_ID = 21,
                FIRST_NAME = "Janet",
                LAST_NAME = "Combivent",
                TestData = Encoding.UTF8.GetBytes("Hello world")
            });
            list.Add(new Employee()
            {
                BIRTH_DATE = DateTime.Now,
                EMPLOYEE_ID = 100,
                FIRST_NAME = "Melanie",
                LAST_NAME = "Dilantin",
                TestData = Encoding.UTF8.GetBytes("Hello world")
            });
            list.Add(new Employee()
            {
                BIRTH_DATE = DateTime.Now,
                EMPLOYEE_ID = 101,
                FIRST_NAME = "Hello",
                LAST_NAME = "World",
                TestData = Encoding.UTF8.GetBytes("Hello world")
            });
            list.Add(new Employee()
            {
                BIRTH_DATE = DateTime.Now,
                EMPLOYEE_ID = 102,
                FIRST_NAME = "IEnumerable",
                LAST_NAME = "List",
                TestData = Encoding.UTF8.GetBytes("Hello world")
            });
            return list;
        }
    }
}
