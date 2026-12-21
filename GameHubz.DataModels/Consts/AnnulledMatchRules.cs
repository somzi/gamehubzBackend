namespace GameHubz.DataModels.Consts
{
    /// <summary>
    /// A played match that a cascade took out of the bracket stays in both players' match history,
    /// marked as annulled. Whether it also counts is one product decision, made here and nowhere else.
    /// </summary>
    public static class AnnulledMatchRules
    {
        /// <summary>
        /// True: annulled matches count in statistics, form, win streak, head-to-head and the hub
        /// leaderboard, so the numbers agree with the history list. False: they are only listed.
        /// </summary>
        public static bool CountInStatistics => true;
    }
}
