using MembersGuild.API.Extensions;
using MembersGuild.Data.Contexts;
using Microsoft.EntityFrameworkCore;

namespace MembersGuild.API.Services;

// Hourly check: once a club's local calendar has rolled into a new year, freeze last year's leaderboard.
// Safe to re-run: skips any club that already has a snapshot for that year.
public class LeaderboardSnapshotWorker : BackgroundService
{
    private const int FirstSeason = 2026;   // never auto-snapshot earlier years from partial data

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<LeaderboardSnapshotWorker> _logger;

    public LeaderboardSnapshotWorker(IServiceScopeFactory scopes, ILogger<LeaderboardSnapshotWorker> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _logger.LogInformation("Leaderboard snapshot worker started");

        try { await Task.Delay(TimeSpan.FromMinutes(2), ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try { await RunOnceAsync(); }
            catch (Exception ex) { _logger.LogError(ex, "Leaderboard snapshot run failed"); }

            try { await Task.Delay(TimeSpan.FromHours(1), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RunOnceAsync()
    {
        using var scope = _scopes.CreateScope();
        var platformDb = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<ClubDbContextFactory>();
        var leaderboard = scope.ServiceProvider.GetRequiredService<LeaderboardService>();

        var schemas = await platformDb.Database
            .SqlQuery<string>($@"SELECT schema_name AS ""Value"" FROM information_schema.schemata WHERE schema_name LIKE 'club!_%' ESCAPE '!'")
            .ToListAsync();

        foreach (var schema in schemas)
        {
            try
            {
                await using var db = factory.CreateForSchema(schema);
                var saved = await leaderboard.EnsurePreviousSeasonSnapshotAsync(db, FirstSeason);
                if (saved > 0)
                    _logger.LogInformation("Leaderboard snapshot saved for {Schema}: {Rows} members", schema, saved);
            }
            catch (Exception ex)
            {
                // One broken or un-migrated schema must not stop the others
                _logger.LogError(ex, "Leaderboard snapshot failed for {Schema}", schema);
            }
        }
    }
}