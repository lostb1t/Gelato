using System.Diagnostics;
using Gelato.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Gelato.Controllers;

/// <summary>The settings page's Status tab: the checks, which only read, and the fix for one problem.</summary>
[ApiController]
[Route("gelato/health")]
[Authorize(Policy = Policies.RequiresElevation)]
public class HealthController(
    HealthService health,
    HealthReport report,
    Timings timings,
    ILogger<HealthController> logger
) : ControllerBase
{
    /// <summary>What this server can tell by itself, in one quick answer.</summary>
    [HttpGet]
    public ActionResult<object> Get()
    {
        var watch = Stopwatch.StartNew();
        var problems = health.CheckLibraries();
        var import = health.GetImport();
        var counts = health.GetCounts();
        return Ok(
            new
            {
                Problems = problems,
                Import = import,
                Counts = counts,
                Hidden = health.GetHidden(),
                Timings = timings.Summarize(),
                Milliseconds = watch.ElapsedMilliseconds,
            }
        );
    }

    /// <summary>What the addon has to answer for: apart, so a slow one holds nothing up.</summary>
    [HttpGet("addon")]
    public async Task<ActionResult<object>> GetAddon() =>
        Ok(new { Problems = await health.CheckAddonsAsync().ConfigureAwait(false) });

    /// <summary>The tab as text for an issue report, without anything that is the user's own.</summary>
    [HttpGet("report")]
    public async Task<ActionResult<object>> GetReport() =>
        Ok(new { Text = await report.BuildAsync().ConfigureAwait(false) });

    /// <summary>
    /// Fixes one problem the check still finds. The request only names it; 404 when it is gone or
    /// is one without a fix.
    /// </summary>
    [HttpPost("fix")]
    public ActionResult Fix([FromBody] HealthFixRequest request)
    {
        try
        {
            return health.Fix(request) ? NoContent() : NotFound("This problem is no longer there.");
        }
        catch (Exception ex)
            when (ex
                    is ArgumentException
                        or IOException
                        or UnauthorizedAccessException
                        or NotSupportedException
            )
        {
            logger.LogWarning(ex, "Could not fix {Code}", request.Code);
            return BadRequest(ex.Message);
        }
    }
}
