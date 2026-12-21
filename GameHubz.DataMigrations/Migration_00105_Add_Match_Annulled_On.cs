namespace GameHubz.DataMigrations
{
    [Migration(105, "Keep played matches that a cascade took out of the bracket")]
    public class Migration_00105_Add_Match_Annulled_On : ForwardOnlyMigration
    {
        public override void Up()
        {
            // Null on every existing row. Must run BEFORE the 4.3.0 backend: every match query reads it.
            Alter.Table("Match")
                .AddColumn("AnnulledOn").AsDateTime().Nullable();
        }
    }
}
