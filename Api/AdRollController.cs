using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AdRoll.Api;

/// <summary>
/// Endpoints for the web client script: /AdRoll/client.js, /AdRoll/State,
/// /AdRoll/Break and /AdRoll/Skip.
/// </summary>
[ApiController]
[Route("AdRoll")]
public class AdRollController : ControllerBase
{
    // Jellyfin puts the signed-in user's id in this claim.
    private const string UserIdClaim = "Jellyfin-UserId";

    private readonly MidRollService _midRoll;

    public AdRollController(MidRollService midRoll)
    {
        _midRoll = midRoll;
    }

    /// <summary>The script the web app loads (no sign-in needed: it's just code).</summary>
    [HttpGet("client.js")]
    [AllowAnonymous]
    public ActionResult GetClientScript()
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.AdRoll.Web.client.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers["Cache-Control"] = "no-cache";
        return File(stream, "application/javascript");
    }

    [HttpGet("State")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult<ClientState> GetState([FromQuery] string deviceId, [FromQuery] bool overlay = false, [FromQuery] Guid? itemId = null, [FromQuery] bool selfManaged = false)
    {
        if (GetUserId() is not Guid userId)
        {
            return Unauthorized();
        }

        var state = _midRoll.GetClientState(deviceId, userId, overlay, itemId, selfManaged);
        return state is null ? NoContent() : Ok(state);
    }

    [HttpGet("NextAds")]
    [Authorize]
    public ActionResult<List<Guid>> NextAds([FromQuery] int count = 1)
    {
        return Ok(_midRoll.NextAdIds(count));
    }

    [HttpPost("BreakDone")]
    [Authorize]
    public ActionResult BreakDone([FromQuery] string deviceId, [FromQuery] int index, [FromQuery] Guid? itemId = null)
    {
        if (GetUserId() is not Guid userId)
        {
            return Unauthorized();
        }

        return _midRoll.MarkBreakDone(deviceId, userId, index, itemId) ? Ok() : NoContent();
    }

    [HttpPost("Break")]
    [Authorize]
    public ActionResult StartBreak([FromQuery] string deviceId, [FromQuery] long positionTicks)
    {
        if (GetUserId() is not Guid userId)
        {
            return Unauthorized();
        }

        return _midRoll.StartBreakFromClient(deviceId, userId, positionTicks) ? Ok() : NoContent();
    }

    [HttpPost("Skip")]
    [Authorize]
    public async Task<ActionResult> Skip([FromQuery] string deviceId)
    {
        if (GetUserId() is not Guid userId)
        {
            return Unauthorized();
        }

        return await _midRoll.SkipAd(deviceId, userId).ConfigureAwait(false) ? Ok() : NoContent();
    }

    [HttpPost("AdEnding")]
    [Authorize]
    public async Task<ActionResult> AdEnding([FromQuery] string deviceId)
    {
        if (GetUserId() is not Guid userId)
        {
            return Unauthorized();
        }

        return await _midRoll.AdEnding(deviceId, userId).ConfigureAwait(false) ? Ok() : NoContent();
    }

    private Guid? GetUserId()
    {
        var value = User.FindFirst(UserIdClaim)?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(value, out var id) ? id : null;
    }
}
