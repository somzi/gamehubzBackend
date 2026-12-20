namespace GameHubz.Logic.Services
{
    internal static class TournamentRoster
    {
        // Use the draw's own entry lock, from the eligibility check through SaveChanges. This
        // also protects a team and its memberships, which the profile uses to attribute titles.
        internal static Task RemoveBeforeDrawAsync(
            AppBaseService service, Guid tournamentId, Func<Task> remove)
        {
            var uow = service.AppUnitOfWork;
            return uow.ExecuteInTransactionAsync(async () =>
            {
                await uow.TournamentRepository.LockEntry(tournamentId);
                if (!await uow.TournamentRepository.CanRemoveEntrants(tournamentId))
                    throw new BusinessRuleException(service.LocalizationService["BusinessRule.RosterRemovalClosed"]);

                await remove();
                return true;
            });
        }
    }
}
