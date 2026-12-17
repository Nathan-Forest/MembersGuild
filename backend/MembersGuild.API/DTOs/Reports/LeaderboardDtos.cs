namespace MembersGuild.API.DTOs.Reports;

public record LeaderboardEntry(int Rank, int? UserId, string Name, int Sessions);

public record LeaderboardReport(
    int Year,
    bool IsSnapshot,
    DateTime? SnapshotTakenAt,
    List<int> AvailableYears,
    List<LeaderboardEntry> Entries);

public record DashboardLeaderboardEntry(int Rank, string Name, int Sessions, bool IsMe);

public record MyLeaderboardPosition(int Rank, int Sessions, int TotalMembers);

public record DashboardLeaderboard(
    bool Enabled,
    int Season,
    List<DashboardLeaderboardEntry> Top,
    MyLeaderboardPosition? Me);

public record SnapshotResult(int Saved, string? Error);