namespace GameHubz.DataMigrations
{
    [Migration(104, "Store both players on completed solo matches")]
    public class Migration_00104_Backfill_Solo_Match_Players : ForwardOnlyMigration
    {
        public override void Up()
        {
            // Older results name their players only through the tournament entries, so a later change of
            // an entry could move or hide a played match. New results store both players themselves; this
            // does the same for the existing ones, removed entries included. Rows a swap already stamped
            // are left alone. The application reads both shapes, so it does not depend on this running.
            Execute.Sql("""
                UPDATE "Match" m
                SET "HomeUserId" = h."UserId", "AwayUserId" = a."UserId"
                FROM "TournamentParticipant" h, "TournamentParticipant" a
                WHERE m."TeamMatchId" IS NULL
                  AND m."Status" = 4
                  AND m."HomeUserId" IS NULL AND m."AwayUserId" IS NULL
                  AND (m."WinnerParticipantId" IS NOT NULL
                       OR m."HomeUserScore" IS NOT NULL OR m."AwayUserScore" IS NOT NULL)
                  AND h."Id" = m."HomeParticipantId" AND h."UserId" IS NOT NULL
                  AND a."Id" = m."AwayParticipantId" AND a."UserId" IS NOT NULL;
                """);
        }
    }
}
