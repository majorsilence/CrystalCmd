using Majorsilence.CrystalCmd.Routing;
using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace Majorsilence.CrystalCmd.Server.Controllers
{
    /// <summary>
    /// The v1 export endpoints: tables as CSV inside one JSON request, held in memory and in
    /// the queue database. Superseded by <see cref="ReportsV2Controller"/> (<c>/v2/reports</c>),
    /// which streams tables of any size as Apache Arrow. Kept working for existing clients.
    /// </summary>
    [Obsolete("Use /v2/reports (ReportsV2Controller): tables as Apache Arrow streams, of any size. /export and /export/poll keep working for existing clients.")]
    [DeprecatedEndpoint("/" + Majorsilence.CrystalCmd.Common.V2.ReportsV2Api.RoutePrefix)]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme + ",Basic")]
    public class ExportController : ControllerBase
    {
        private readonly ILogger<ExportController> _logger;
        private readonly IConfiguration _configuration;

        public ExportController(ILogger<ExportController> logger, IConfiguration configuration)
        {
            _logger = logger;
            _configuration = configuration;
        }

        [HttpPost("/export")]
        public async Task<IActionResult> Export()
        {
            var headers = Request.Headers;

            var baseRoute = new BaseRoute(_logger);
            var inputResults = await baseRoute.ReadInput(Request.Body, Request.ContentType, BaseRoute.HeadersFromAsp(headers));
            RoutingDecision route;
            try
            {
                route = Routing.Route(inputResults.ReportData, inputResults.ReportTemplate, inputResults.Id, _configuration, _logger);
            }
            catch (BackendRefusedException ex)
            {
                return BadRequest(ex.Message);
            }
            Routing.AddResponseHeaders(Response, route);
            var queue = WorkQueue.CreateDefault(route.ReportsChannel, _configuration);
            await queue.Enqueue(new QueueItem()
            {
                Data = inputResults.ReportData,
                ReportTemplate = inputResults.ReportTemplate,
                Id = inputResults.Id
            });
            RenderMetrics.RecordRouted(route.Backend, RenderMetrics.ExportKind);

            // Poll for result
            byte[] bytes = null;
            string fileExt = "pdf";
            string mimeType = "application/octet-stream";
            try
            {
                for (int i = 0; i < 60; i++)
                {
                    var result = await queue.Get(inputResults.Id);
                    if (result.Status == WorkItemStatus.Processing || result.Status == WorkItemStatus.Pending)
                    {
                        await Task.Delay(500);
                        continue;
                    }
                    else if (result.Status == WorkItemStatus.Completed)
                    {
                        bytes = result.Report.FileContent;
                        fileExt = result.Report.Format;
                        mimeType = result.Report.Format == "pdf" ? "application/pdf" : "application/octet-stream";
                        break;
                    }
                    else
                    {
                        if (result.Status == WorkItemStatus.Failed)
                        {
                            return StatusCode(500, string.IsNullOrWhiteSpace(result.ErrorMessage)
                                ? "Report generation failed."
                                : $"Report generation failed: {result.ErrorMessage}");
                        }
                        return StatusCode(500, "Timed out waiting.  You should use the export/poll POST then GET flow. See https://github.com/majorsilence/CrystalCmd/wiki/Polled-report-generation-(export-poll).");
                    }
                }

                if (bytes == null)
                    return StatusCode(500);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error exporting report");
                return StatusCode(500);
            }

            return File(bytes, mimeType, $"report.{fileExt}");
        }

        [HttpPost("/export/poll")]
        public async Task<IActionResult> ExportPollPost()
        {
            var headers = Request.Headers;

            var baseRoute = new BaseRoute(_logger);
            var inputResults = await baseRoute.ReadInput(Request.Body, Request.ContentType, BaseRoute.HeadersFromAsp(headers));
            RoutingDecision route;
            try
            {
                route = Routing.Route(inputResults.ReportData, inputResults.ReportTemplate, inputResults.Id, _configuration, _logger);
            }
            catch (BackendRefusedException ex)
            {
                return BadRequest(ex.Message);
            }
            Routing.AddResponseHeaders(Response, route);
            var queue = WorkQueue.CreateDefault(route.ReportsChannel, _configuration);
            await queue.Enqueue(new QueueItem()
            {
                Id = inputResults.Id,
                ReportTemplate = inputResults.ReportTemplate,
                Data = inputResults.ReportData
            });
            RenderMetrics.RecordRouted(route.Backend, RenderMetrics.ExportKind);
            // Return a handle bound to the authenticated caller so other principals cannot
            // poll for this report by guessing/replaying its id.
            return Ok(PollTokenProtector.Protect(inputResults.Id, User, _configuration));
        }

        [HttpGet("/export/poll")]
        public async Task<IActionResult> ExportPollGet([FromHeader(Name = "id")] string id)
        {
            var headers = Request.Headers;

            if (string.IsNullOrWhiteSpace(id))
                return BadRequest();

            if (!PollTokenProtector.TryUnprotect(id, User, _configuration, out var reportId))
                return NotFound();

            var queue = WorkQueue.CreateDefault("crystal-reports", _configuration);
            var result = await queue.Get(reportId);

            if (result.Status == WorkItemStatus.Unknown)
                return NotFound();
            if (result.Status == WorkItemStatus.Completed)
            {
                if (result.Report.Metadata != null && result.Report.Metadata.StartsWith(QueueProcessor.StoredMetadataPrefix, StringComparison.Ordinal))
                    return Conflict("This report was created through /v2/reports; download it from /v2/reports/{id}/output.");
                var bytes = result.Report.FileContent;
                var fileName = result.Report.FileName;
                var mimeType = result.Report.Format == "pdf" ? "application/pdf" : "application/octet-stream";
                return File(bytes, mimeType, fileName);
            }
            else if (result.Status == WorkItemStatus.Failed)
            {
                // Surface the worker's stored (sanitized) error so callers see why the
                // report failed instead of a bare 500 with no body.
                return StatusCode(500, string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "Report generation failed."
                    : $"Report generation failed: {result.ErrorMessage}");
            }
            else if (result.Status == WorkItemStatus.Processing || result.Status == WorkItemStatus.Pending)
                return Accepted("Processing report");
            else
                return StatusCode(452, "Unknown");
        }
    }
}
