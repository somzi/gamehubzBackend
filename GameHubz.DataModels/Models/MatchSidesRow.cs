namespace GameHubz.DataModels.Models
{
    /// <summary>
    /// Who is on a match as committed: the two spots, the players written on the row (a team
    /// sub-match's lineup, or the players who played a solo match whose spot changed hands since),
    /// and the users holding the two spots right now. Read under the advancement lock to refuse a
    /// result write that was loaded before a swap.
    /// </summary>
    public sealed class MatchSidesRow
    {
        public GameHubz.DataModels.Enums.MatchStatus Status { get; set; }

        // A score or proposal may have waited behind a round edit.
        public int? BestOf { get; set; }
        public int? TiebreakBestOf { get; set; }
        public DateTime? RoundOpenAt { get; set; }
        public DateTime? RoundDeadline { get; set; }
        public int RoundReminderStage { get; set; }

        public Guid? WinnerParticipantId { get; set; }

        public Guid? HomeParticipantId { get; set; }

        public Guid? AwayParticipantId { get; set; }

        public Guid? HomeUserId { get; set; }

        public Guid? AwayUserId { get; set; }

        public Guid? HomeParticipantUserId { get; set; }

        public Guid? AwayParticipantUserId { get; set; }

        /// <summary>Who filed the result now waiting to be confirmed; null when none is pending.</summary>
        public Guid? ProposedByUserId { get; set; }

        /// <summary>Current status for result writes. Null if the tournament or its hub is gone.</summary>
        public GameHubz.DataModels.Enums.TournamentStatus? TournamentStatus { get; set; }
    }
}
