namespace GameHubz.Logic.Interfaces
{
    public interface IMatchRepository : IRepository<MatchEntity>
    {
        /// <summary>Stages just the help-request fields for the next unit-of-work save.</summary>
        void UpdateAdminHelp(MatchEntity match, Guid modifiedBy);

        Task<PlayerStatsDto> GetStatsByUserId(Guid userId);

        Task<List<MatchListItemDto>> GetLastMatchesByUserId(Guid userId, int pageSize, int pageNumber);

        Task<MatchEntity?> GetWithStage(Guid userId);

        /// <summary>
        /// Writes the two players who played a solo match onto its row, only when it carries none yet.
        /// Done for a spot's played matches right before the spot changes hands (participant swap),
        /// so those results stay with the players who played them. Returns whether the row was written.
        /// </summary>
        Task<bool> TryStampPlayedBy(Guid matchId, Guid homeUserId, Guid awayUserId);

        /// <summary>
        /// Stamps CheckInResolvedOn on a still-scheduled, still-unruled match and reports whether
        /// this caller is the one that got it. The ready-check sweep's claim. Only succeeds while
        /// both check-in stamps still match the ones the ruling was decided on.
        /// </summary>
        Task<bool> TryClaimCheckInResolution(Guid matchId, DateTime resolvedOn, bool homeIn, bool awayIn);

        /// <summary>
        /// Atomically stores a result proposal and closes its ready check. Competes with the sweep's
        /// claim so exactly one of proposal or automatic ruling can win.
        /// </summary>
        Task<bool> TrySaveCheckInProposal(
            Guid matchId,
            int homeScore,
            int awayScore,
            string? gamesJson,
            Guid proposedByUserId,
            DateTime resolvedOn);

        /// <summary>An unsaved copy of the row's own columns under a new ID, without its related rows.</summary>
        MatchEntity CopyRow(MatchEntity match);

        /// <summary>
        /// Takes a played match out of the bracket without touching its result: every match that fed it
        /// is pointed at the (already saved) replacement, and the row stays as annulled history of the
        /// two players.
        /// </summary>
        Task Annul(Guid matchId, Guid replacementId, Guid? homeUserId, Guid? awayUserId, DateTime annulledOn);

        /// <summary>
        /// Whether the spot has any match that was played, reported or administratively closed.
        /// </summary>
        Task<bool> HasRecordedMatches(Guid participantId);

        /// <summary>
        /// Stores a result proposal on a match that is still undecided, touching only the proposal
        /// columns. False when the match was decided meanwhile or someone else's report is waiting.
        /// </summary>
        Task<bool> TrySaveProposal(
            Guid matchId,
            int homeScore,
            int awayScore,
            string? gamesJson,
            Guid proposedByUserId,
            DateTime modifiedOn);

        /// <summary>
        /// Clears the waiting proposal of the given player on a match that is still undecided.
        /// False when the match was decided, or that proposal is gone.
        /// </summary>
        Task<bool> TryClearProposal(Guid matchId, Guid proposedByUserId, Guid modifiedBy, DateTime modifiedOn);

        /// <summary>Single-column, conditional write of one side's check-in stamp.</summary>
        Task<bool> TryStampCheckIn(Guid matchId, bool home, DateTime scheduledStart, DateTime checkedInOn);

        /// <summary>Closes the ready check on fixtures whose window had already opened when the check was switched on.</summary>
        Task<int> ExemptOpenCheckIns(Guid tournamentId, DateTime windowOpenedBefore, DateTime resolvedOn);

        /// <summary>Single-side write of offered hours; false when the match is already decided.</summary>
        Task<bool> TrySaveAvailabilitySlots(Guid matchId, bool home, string slotsJson, DateTime setOn);

        /// <summary>Pending → Scheduled at the given kick-off, dropping any old check-in state; false when no longer Pending.</summary>
        Task<bool> TryScheduleFromAvailability(Guid matchId, DateTime scheduledStart, DateTime modifiedOn);

        /// <summary>Confirms an externally agreed time without updating participants or other match data.</summary>
        Task<bool> TrySetScheduled(Guid matchId, DateTime scheduledStart, Guid modifiedByUserId);

        /// <summary>Clears only the schedule, availability and check-in columns of a Scheduled match.</summary>
        Task<bool> TryClearSchedule(Guid matchId, DateTime modifiedOn, Guid modifiedByUserId);

        Task<MatchEntity?> GetWithTournamentStage(Guid id);

        Task<bool> IsExistingByStageId(Guid? id);

        Task<bool> HasMatchesForStage(Guid value);

        Task<List<MatchOverviewDto>> GetByUser(Guid userId);

        Task<List<MatchBadgeRow>> GetActiveForUserBadge(Guid userId);

        Task<int> CountAdminHelpForHubs(List<Guid> hubIds);

        Task<List<TournamentCountRow>> GetAdminHelpCountsByTournament(List<Guid> hubIds);

        Task<int> CountPendingApprovalsForHubs(List<Guid> hubIds);

        Task<List<TournamentCountRow>> GetPendingApprovalCountsByTournament(List<Guid> hubIds);

        Task<MatchEntity?> GetWithParticipants(Guid matchId);

        Task<MatchAvailabilityDto?> GetAvailability(Guid id, Guid userId);

        Task<MatchAvailabilityAdminDto?> GetAvailabilityForAdmin(Guid id);

        Task<List<MatchAdminHelpItemDto>> GetAdminHelpRequests(Guid tournamentId);

        Task<List<MatchPendingApprovalItemDto>> GetPendingApprovalMatches(Guid tournamentId);

        Task<bool> AreAllMatchesFinishedInTournament(Guid tournamentId);

        Task<List<MatchEntity>> GetByStageId(Guid groupStageId);

        /// <summary>
        /// The two participant ids as committed right now, or null when the match no longer exists.
        /// Result writes compare this with the row they loaded, so a report never lands on a fixture
        /// whose players changed underneath it.
        /// </summary>
        /// <summary>Who is on the match as committed — see <see cref="MatchSidesRow"/>. Null when the match is gone.</summary>
        Task<MatchSidesRow?> GetSides(Guid matchId);

        // Every match in a tournament. Spans all stages — needed for double elimination, where a
        // Losers-Bracket match's loser-edge feeder lives in the Winners stage. Used by the
        // double-walkover settle pass, which reloads committed state between saves.
        Task<List<MatchEntity>> GetAllByTournamentId(Guid tournamentId);

        // Clears the EF change tracker so the next read starts from committed state. The settle pass
        // saves-then-reloads in a loop, so it must drop prior instances to avoid identity collisions.
        void DetachAll();

        Task<List<GroupMatchStatsRow>> GetCompletedSoloMatchStatsForGroup(Guid stageId, Guid? groupId, Guid? excludeMatchId);

        // Tracked for field-level edits. Read only while holding this tournament's advancement lock.
        Task<List<MatchEntity>> GetRoundForUpdate(Guid tournamentId, int roundNumber, Guid? stageId);

        Task<List<MatchEntity>> GetByTournamentAndRound(Guid tournamentId, int roundNumber);

        Task<List<MatchEntity>> GetByStageAndRound(Guid stageId, int roundNumber);

        Task<List<MatchEntity>> GetByStageAndRoundWithParticipants(Guid stageId, int roundNumber);

        Task<MatchResultDetailDto?> GetWithEvidence(Guid id);

        Task<MatchUploadDto> GetForMatchEvidence(Guid matchId);

        Task<List<PerformanceDto>> GetPerformanceByUserId(Guid userId);

        Task<List<PerformanceV2Dto>> GetPerformanceByUserIdV2(Guid userId);

        Task<List<string>> GetOutcomesByUserId(Guid userId);

        Task<HeadToHeadDto> GetHeadToHead(Guid userId, Guid opponentId);
    }
}
