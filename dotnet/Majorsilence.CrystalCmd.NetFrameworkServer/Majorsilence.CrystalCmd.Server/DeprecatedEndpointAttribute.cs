using Microsoft.AspNetCore.Mvc.Filters;

namespace Majorsilence.CrystalCmd.Server
{
    /// <summary>
    /// Marks an endpoint as superseded in its responses (RFC 9745 <c>Deprecation</c> and an
    /// RFC 8288 <c>successor-version</c> link), so clients and gateways can see it without
    /// reading the documentation. The endpoint keeps working.
    /// </summary>
    internal sealed class DeprecatedEndpointAttribute : ActionFilterAttribute
    {
        private readonly string _successor;

        public DeprecatedEndpointAttribute(string successor)
        {
            _successor = successor;
        }

        public override void OnActionExecuting(ActionExecutingContext context)
        {
            var headers = context.HttpContext.Response.Headers;
            headers["Deprecation"] = "true";
            headers["Link"] = $"<{_successor}>; rel=\"successor-version\"";
            base.OnActionExecuting(context);
        }
    }
}
