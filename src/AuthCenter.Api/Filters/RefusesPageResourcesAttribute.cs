using AuthCenter.Contracts.Responses;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AuthCenter.Api.Filters;

/// <summary>
/// For what only a navigation, or a frame, asks for. The pages show images of others, such as the logo of an
/// application, whose server can redirect the browser here: it would come with the session, which
/// SameSite does not stop because the page is AuthCenter's own. Browsers say what they load it as.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RefusesPageResourcesAttribute : Attribute, IResourceFilter
{
    private static readonly string[] Resources = ["image", "style", "script", "font", "audio", "video"];

    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if (Resources.Contains(context.HttpContext.Request.Headers["Sec-Fetch-Dest"].ToString(), StringComparer.OrdinalIgnoreCase))
            context.Result = new BadRequestObjectResult(ApiResponse<object>.Fail("INVALID_REQUEST", "This address cannot be loaded as part of a page."));
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
