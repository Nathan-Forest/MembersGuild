namespace MembersGuild.Data.Models.Club;

public class LeaderboardSnapshot
{
    public int Id { get; set; }
    public int Year { get; set; }
    public int Rank { get; set; }
    public int? UserId { get; set; }   // deliberately no FK, so history survives a member being deleted
    public string MemberName { get; set; } = string.Empty;
    public int Sessions { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}