using MembersGuild.API.DTOs.Reports;
using MembersGuild.API.Extensions;
using MembersGuild.Data.Contexts;
using MembersGuild.Data.Models.Club;
using Microsoft.EntityFrameworkCore;

namespace MembersGuild.API.Services;

public class LeaderboardService
{
    private const int MinYear = 2000;
    private readonly ClubDbContextFactory _dbFactory;

    public LeaderboardService(ClubDbContextFactory dbFactory) => _dbFactory = dbFactory;

    private record Row(int? UserId, string First, string Last, int Sessions)
    {
        public string FullName => $"{First} {Last}".Trim();
        public string ShortName => string.IsNullOrWhiteSpace(Last)
            ? First
            : $"{First} {Last.Trim()[0]}.";
    }

    private record RankedRow(int Rank, Row Row);

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static async Task<TimeZoneInfo> GetTzAsync(ClubDbContext db)
    {
        var id = await db.ClubSettings
            .Where(s => s.Key == "club_timezone")
            .Select(s => s.Value)
            .FirstOrDefaultAsync() ?? "Australia/Brisbane";
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch { return TimeZoneInfo.FindSystemTimeZoneById("Australia/Brisbane"); }
    }

    private static int CurrentYear(TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).Year;

    private static (DateTime startUtc, DateTime endUtc) YearRangeUtc(int year, TimeZoneInfo tz) =>
        (TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), tz),
         TimeZoneInfo.ConvertTimeToUtc(new DateTime(year + 1, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), tz));

    // Active non-CATS members, each with their attended + late count for the club-local calendar year.
    // Guests live in their own table so they never appear here.
    private static async Task<List<Row>> LoadRowsAsync(ClubDbContext db, int year, TimeZoneInfo tz)
    {
        var (startUtc, endUtc) = YearRangeUtc(year, tz);

        var counts = await db.AttendanceRecords
            .Where(r => (r.Status == "attended" || r.Status == "late")
                     && r.Session!.StartTime >= startUtc
                     && r.Session.StartTime < endUtc
                     && !r.Session.IsCancelled)
            .GroupBy(r => r.UserId)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToListAsync();

        var countByUser = counts.ToDictionary(c => c.UserId, c => c.Count);

        var users = await db.Users
            .Where(u => u.IsActive && u.Role != "cats")
            .Select(u => new { u.Id, u.FirstName, u.LastName })
            .ToListAsync();

        return users
            .Select(u => new Row(u.Id, u.FirstName, u.LastName, countByUser.GetValueOrDefault(u.Id)))
            .ToList();
    }

    // Shared ranking: 1, 2, 2, 4. Ties broken alphabetically by surname for display order only.
    private static List<RankedRow> RankRows(IEnumerable<Row> rows)
    {
        var ordered = rows
            .OrderByDescending(r => r.Sessions)
            .ThenBy(r => r.Last, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.First, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<RankedRow>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var rank = i > 0 && ordered[i].Sessions == ordered[i - 1].Sessions
                ? result[i - 1].Rank
                : i + 1;
            result.Add(new RankedRow(rank, ordered[i]));
        }
        return result;
    }

    // ── Report (staff) ────────────────────────────────────────────────────────

    public async Task<LeaderboardReport> GetReportAsync(int? year)
    {
        await using var db = _dbFactory.CreateForCurrentClub();
        var tz = await GetTzAsync(db);
        var current = CurrentYear(tz);

        var y = year ?? current;
        if (y > current || y < MinYear) y = current;

        // Season dropdown: every year from the first session onward, plus any saved snapshot years
        var snapshotYears = await db.LeaderboardSnapshots.Select(s => s.Year).Distinct().ToListAsync();
        var firstSession = await db.Sessions.Select(s => (DateTime?)s.StartTime).MinAsync();
        var firstYear = firstSession.HasValue
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(firstSession.Value, DateTimeKind.Utc), tz).Year
            : current;

        var years = Enumerable.Range(firstYear, Math.Max(1, current - firstYear + 1))
            .Union(snapshotYears)
            .Where(v => v <= current)
            .Distinct()
            .OrderByDescending(v => v)
            .ToList();

        // Completed season with a saved snapshot -> serve the frozen copy
        if (y < current)
        {
            var snap = await db.LeaderboardSnapshots
                .Where(s => s.Year == y)
                .OrderBy(s => s.Rank).ThenBy(s => s.MemberName)
                .ToListAsync();

            if (snap.Count > 0)
            {
                return new LeaderboardReport(
                    y, true, snap.Max(s => s.CreatedAt), years,
                    snap.Select(s => new LeaderboardEntry(s.Rank, s.UserId, s.MemberName, s.Sessions)).ToList());
            }
        }

        // Current season (live) or a past season with no snapshot yet (computed live)
        var ranked = RankRows(await LoadRowsAsync(db, y, tz));
        return new LeaderboardReport(
            y, false, null, years,
            ranked.Select(r => new LeaderboardEntry(r.Rank, r.Row.UserId, r.Row.FullName, r.Row.Sessions)).ToList());
    }

    // ── Dashboard (every member) ──────────────────────────────────────────────

    public async Task<DashboardLeaderboard> GetDashboardAsync(int userId)
    {
        await using var db = _dbFactory.CreateForCurrentClub();
        var tz = await GetTzAsync(db);
        var season = CurrentYear(tz);

        var flag = await db.ClubSettings
            .Where(s => s.Key == "leaderboard_enabled")
            .Select(s => s.Value)
            .FirstOrDefaultAsync();
        var enabled = !string.Equals(flag?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
        if (!enabled) return new DashboardLeaderboard(false, season, [], null);

        var ranked = RankRows(await LoadRowsAsync(db, season, tz));

        // Top 10 by rank, ties at the cut-off included (capped at 15 rows), nobody on zero
        var top = ranked
            .Where(r => r.Row.Sessions > 0 && r.Rank <= 10)
            .Take(15)
            .Select(r => new DashboardLeaderboardEntry(r.Rank, r.Row.ShortName, r.Row.Sessions, r.Row.UserId == userId))
            .ToList();

        var me = ranked.FirstOrDefault(r => r.Row.UserId == userId);
        var myPosition = me != null && !top.Any(t => t.IsMe)
            ? new MyLeaderboardPosition(me.Rank, me.Row.Sessions, ranked.Count)
            : null;

        return new DashboardLeaderboard(true, season, top, myPosition);
    }

    // ── Snapshots ─────────────────────────────────────────────────────────────

    // Webmaster-triggered: completed seasons only, overwrites any existing snapshot for that year.
    public async Task<SnapshotResult> SaveSnapshotForCurrentClubAsync(int year)
    {
        await using var db = _dbFactory.CreateForCurrentClub();
        var tz = await GetTzAsync(db);

        if (year < MinYear || year >= CurrentYear(tz))
            return new SnapshotResult(0, "Only completed seasons can be saved as a snapshot.");

        var saved = await SaveSnapshotAsync(db, year, tz);
        return saved == 0
            ? new SnapshotResult(0, $"No attendance found for {year}, so nothing was saved.")
            : new SnapshotResult(saved, null);
    }

    // Used by the background worker: snapshot last year once, if it hasn't been saved yet.
    public async Task<int> EnsurePreviousSeasonSnapshotAsync(ClubDbContext db, int firstSeason)
    {
        var tz = await GetTzAsync(db);
        var previous = CurrentYear(tz) - 1;

        if (previous < firstSeason) return 0;
        if (await db.LeaderboardSnapshots.AnyAsync(s => s.Year == previous)) return 0;

        return await SaveSnapshotAsync(db, previous, tz);
    }

    // Stores members with at least one session. Returns rows saved (0 = nothing to save, existing data untouched).
    private static async Task<int> SaveSnapshotAsync(ClubDbContext db, int year, TimeZoneInfo tz)
    {
        var ranked = RankRows(await LoadRowsAsync(db, year, tz))
            .Where(r => r.Row.Sessions > 0)
            .ToList();

        if (ranked.Count == 0) return 0;

        await using var tx = await db.Database.BeginTransactionAsync();

        await db.LeaderboardSnapshots.Where(s => s.Year == year).ExecuteDeleteAsync();

        db.LeaderboardSnapshots.AddRange(ranked.Select(r => new LeaderboardSnapshot
        {
            Year = year,
            Rank = r.Rank,
            UserId = r.Row.UserId,
            MemberName = r.Row.FullName,
            Sessions = r.Row.Sessions,
        }));

        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return ranked.Count;
    }
}