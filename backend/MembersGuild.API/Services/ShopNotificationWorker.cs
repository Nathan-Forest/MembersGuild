using MembersGuild.API.Extensions;
using MembersGuild.Data.Contexts;
using Microsoft.EntityFrameworkCore;

namespace MembersGuild.API.Services;

public class ShopNotificationWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ShopNotificationWorker> _log;

    public ShopNotificationWorker(IServiceScopeFactory scopes, ILogger<ShopNotificationWorker> log)
    {
        _scopes = scopes;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation("Shop notification worker started");
        try { await Task.Delay(TimeSpan.FromMinutes(1), ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try { await RunOnceAsync(ct); }
            catch (Exception ex) { _log.LogError(ex, "Shop notification sweep failed"); }

            try { await Task.Delay(TimeSpan.FromMinutes(2), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var platformDb = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<ClubDbContextFactory>();
        var notify = scope.ServiceProvider.GetRequiredService<ShopNotificationService>();

        var schemas = await platformDb.Database
            .SqlQueryRaw<string>("SELECT schema_name AS \"Value\" FROM information_schema.schemata WHERE schema_name LIKE 'club!_%' ESCAPE '!'")
            .ToListAsync(ct);

        foreach (var schema in schemas)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var slug = schema["club_".Length..];
                var club = await platformDb.Clubs.AsNoTracking().FirstOrDefaultAsync(c => c.Slug == slug, ct);
                if (club is null) continue;

                await using var db = factory.CreateForSchema(schema);
                                var brand = new ClubBrand(club.Slug, club.DisplayName, club.LogoUrl, club.PrimaryColor);
                await notify.SweepAsync(db, brand);
                await notify.SendWeeklyReportIfDueAsync(db, brand);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Shop notification sweep failed for {Schema}", schema);
            }
        }
    }
}