namespace GameHubz.DataModels.Models
{
    public class MatchListItemDto
    {
        public Guid MatchId { get; set; }
        public string TournamentName { get; set; } = string.Empty;
        public string HubName { get; set; } = string.Empty;
        public DateTime? ScheduledTime { get; set; }
        public bool? IsWin { get; set; }
        public string OpponentName { get; set; } = string.Empty;
        public int? OpponentScore { get; set; }
        public int? UserScore { get; set; }
        public string? OpponentAvatarUrl { get; set; }
        public string? UserAvatarUrl { get; set; }
        public string? Username { get; set; }

        /// <summary>Played, but later taken out of the bracket because an earlier result was corrected.</summary>
        public bool IsAnnulled { get; set; }
    }
}
