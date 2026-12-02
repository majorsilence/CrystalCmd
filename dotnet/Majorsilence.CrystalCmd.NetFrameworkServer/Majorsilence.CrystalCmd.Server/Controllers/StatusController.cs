using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace Majorsilence.CrystalCmd.Server.Controllers
{
    [ApiController]
    public class StatusController : ControllerBase
    {
        private readonly ILogger<StatusController> _logger;
        private static string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";

        public StatusController(ILogger<StatusController> logger)
        {
            _logger = logger;
        }

        // The version, for a person. The probes are /healthz/live, /healthz/ready and /healthz,
        // which answer from real checks (Majorsilence.CrystalCmd.Monitoring).
        [HttpGet("/status")]
        public IActionResult Status()
        {
            return Ok($"I'm alive {version}");
        }
    }
}
