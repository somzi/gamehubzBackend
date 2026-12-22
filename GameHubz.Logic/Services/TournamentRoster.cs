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

        /// <summary>
        /// Everything that adds someone to a team. Room on the roster and "not in another team" are
        /// decided on what was just read, so entries of one tournament go one at a time: they wait for
        /// each other and for the draw (entry lock), and for members leaving and the final result, which
        /// credits the roster as it is at that moment (advancement lock). <paramref name="change"/> has
        /// to read what it decides on.
        /// </summary>
        internal static async Task<T> WithEntryLocksAsync<T>(
            AppBaseService service, Guid tournamentId, Func<Task<T>> change)
        {
            var uow = service.AppUnitOfWork;
            await uow.TournamentRepository.AcquireAdvancementLock(tournamentId);
            try
            {
                return await uow.ExecuteInTransactionAsync(async () =>
                {
                    await uow.TournamentRepository.LockEntry(tournamentId);
                    return await change();
                });
            }
            finally
            {
                await uow.TournamentRepository.ReleaseAdvancementLock(tournamentId);
            }
        }
    }
}
