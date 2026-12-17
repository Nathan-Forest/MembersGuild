using System.Security.Claims;
using MembersGuild.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MembersGuild.API.Controllers;

[ApiController]
[Route("api/leaderboard")]
[Authorize]
public class LeaderboardController : ControllerBase
{
    private readonly LeaderboardService _leaderboard;

    public LeaderboardController(LeaderboardService leaderboard) => _leaderboard = leaderboard;

    // Dashboard card: any signed-in member
    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var idClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        _ = int.TryParse(idClaim, out var userId);
        return Ok(await _leaderboard.GetDashboardAsync(userId));
    }
}