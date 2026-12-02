using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.Routing;
using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace Majorsilence.CrystalCmd.Server.Controllers
{
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme + ",Basic")]
    public class AnalyzerController : ControllerBase
    {
        private readonly ILogger<AnalyzerController> _logger;
        private readonly IConfiguration _configuration;

        public AnalyzerController(ILogger<AnalyzerController> logger, IConfiguration configuration)
        {
            _logger = logger;
            _configuration = configuration;
        }

        [HttpPost("/analyzer")]
        public async Task<IActionResult> Analyze()
        {
            var headers = Request.Headers;

            var baseRoute = new BaseRoute(_logger);
            var inputResults = await baseRoute.ReadInput(Request.Body, Request.ContentType, BaseRoute.HeadersFromAsp(headers), templateOnly: true);

            byte[] jsonBytes;
            try
            {
                var route = Routing.Route(null, inputResults.ReportTemplate, inputResults.Id, _configuration, _logger);
                jsonBytes = await AnalyzerResultsBytes(inputResults.ReportTemplate, inputResults.Id, route);
            }
            catch (BackendRefusedException ex)
            {
                return BadRequest(ex.Message);
            }
            catch
            {
                return StatusCode(500);
            }

            return File(jsonBytes, "application/json");
        }

        [HttpPost("/analyzer/poll")]
        public async Task<IActionResult> AnalyzePollPost()
        {
            var headers = Request.Headers;

            var baseRoute = new BaseRoute(_logger);
            var inputResults = await baseRoute.ReadInput(Request.Body, Request.ContentType, BaseRoute.HeadersFromAsp(headers), templateOnly: true);

            RoutingDecision route;
            try
            {
                route = Routing.Route(null, inputResults.ReportTemplate, inputResults.Id, _configuration, _logger);
            }
            catch (BackendRefusedException ex)
            {
                return BadRequest(ex.Message);
            }
            var queue = WorkQueue.CreateDefault(route.AnalyzerChannel, _configuration);
            await queue.Enqueue(new QueueItem()
            {
                Data = null,
                ReportTemplate = inputResults.ReportTemplate,
                Id = inputResults.Id
            });
            RenderMetrics.RecordRouted(route.Backend, RenderMetrics.AnalysisKind);

            // Return a handle bound to the authenticated caller (see PollTokenProtector).
            return Ok(PollTokenProtector.Protect(inputResults.Id, User, _configuration));
        }

        [HttpGet("/analyzer/poll")]
        public async Task<IActionResult> AnalyzePollGet([FromHeader(Name = "id")] string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return BadRequest();

            if (!PollTokenProtector.TryUnprotect(id, User, _configuration, out var reportId))
                return NotFound();

            var queue = WorkQueue.CreateDefault("crystal-analyzer", _configuration);
            var result = await queue.Get(reportId);

            if (result.Status == WorkItemStatus.Unknown)
                return NotFound();
            if (result.Status == WorkItemStatus.Completed)
            {
                var response = JsonConvert.DeserializeObject<FullReportAnalysisResponse>(Encoding.UTF8.GetString(result.Report.FileContent));
                var jsonResponse = JsonConvert.SerializeObject(response);
                return File(Encoding.UTF8.GetBytes(jsonResponse), "application/json");
            }
            else if (result.Status == WorkItemStatus.Failed)
            {
                // Surface the worker's stored (sanitized) error so callers see why the
                // analysis failed instead of a bare 500 with no body.
                return StatusCode(500, string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "Report analysis failed."
                    : $"Report analysis failed: {result.ErrorMessage}");
            }
            else if (result.Status == WorkItemStatus.Processing || result.Status == WorkItemStatus.Pending)
                return Accepted("Processing report");
            else
                return StatusCode(452, "Unknown");
        }

        private async Task<byte[]> AnalyzerResultsBytes(byte[] report, string id, RoutingDecision route)
        {
            var queue = WorkQueue.CreateDefault(route.AnalyzerChannel, _configuration);
            await queue.Enqueue(new QueueItem()
            {
                Data = null,
                ReportTemplate = report,
                Id = id
            });
            RenderMetrics.RecordRouted(route.Backend, RenderMetrics.AnalysisKind);

            FullReportAnalysisResponse response = null;
            for (int i = 0; i < 60; i++)
            {
                var result = await queue.Get(id);
                if (result.Status == WorkItemStatus.Processing || result.Status == WorkItemStatus.Pending)
                {
                    await Task.Delay(500); // Wait before polling again
                    continue;
                }
                else if (result.Status == WorkItemStatus.Completed)
                {
                    response = JsonConvert.DeserializeObject<FullReportAnalysisResponse>(Encoding.UTF8.GetString(result.Report.FileContent));
                    break;
                }
                else
                {
                    throw new Exception(string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? "Analyzer failed"
                        : $"Analyzer failed: {result.ErrorMessage}");
                }
            }

            var jsonResponse = JsonConvert.SerializeObject(response);
            return Encoding.UTF8.GetBytes(jsonResponse);
        }
    }
}
