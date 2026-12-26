namespace DfoServer.Persistence;

internal static class BossRushRewardSchema
{
    internal const string Definition = """
        CREATE TABLE character_boss_rush_rank_rewards(
            character_id INTEGER NOT NULL,
            account TEXT NOT NULL,
            day_key INTEGER NOT NULL,
            rank INTEGER NOT NULL CHECK(rank BETWEEN 1 AND 4),
            PRIMARY KEY(character_id,day_key,rank),
            FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
        );
        """;
}
