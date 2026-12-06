using Xunit;

namespace Licenta.Tests.Integration;

/// <summary>
/// The searches behind the "never reach Query Store or cached plans" tests: a search must not find
/// its own plan, and the plan cache can be shown to be searchable even while the server, short of
/// memory, empties it between a call and a search.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class PlanSearchIntegrationTests
{
    [SqlFact]
    public async Task A_search_never_finds_its_own_plan()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);

        // A needle no plan of this database can hold. The first search is compiled with it as a
        // parameter; so is the second, after the plans were thrown away.
        var needle = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Assert.Equal(0, (await database.SearchPlansAsync(needle)).Total);
        await database.ClearPlanCacheAsync();
        Assert.Equal(0, (await database.SearchPlansAsync(needle)).Total);
        Assert.Equal(0, (await database.SearchPlansAsync(needle)).Total);
    }

    [SqlFact]
    public async Task What_a_call_leaves_in_the_plan_cache_is_found()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);

        // The search still sees the plans of others: the text of a procedure that was called.
        await database.CallAsAppAsync("app.usp_Preferences_Get", new Microsoft.Data.SqlClient.SqlParameter("@SessionToken", System.Data.SqlDbType.Binary, 32) { Value = new byte[32] });
        var found = await database.SearchPlansPopulatedAsync("usp_Preferences_Get", s => s.CachedSqlTexts > 0, () => Task.CompletedTask);

        Assert.True(found.CachedSqlTexts > 0);
    }

    [SqlFact]
    public async Task The_cache_is_shown_searchable_in_one_batch_for_a_procedure_a_table_and_a_column()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);

        // None of these was used before: the batch itself puts the plan in the cache.
        Assert.True((await database.SearchCacheAtOnceAsync("usp_Users_ResetPassword")).Texts > 0);
        Assert.True((await database.SearchCacheAtOnceAsync("usp_Retraining_Complete")).Texts > 0);
        Assert.True((await database.SearchCacheAtOnceAsync("usp_Images_Add")).Texts > 0);
        Assert.True((await database.SearchCacheAtOnceAsync("UserPreferences")).Plans > 0);
        Assert.True((await database.SearchCacheAtOnceAsync("LeaseHash")).Plans > 0);
    }

    [SqlFact]
    public async Task A_name_the_database_does_not_have_runs_nothing_and_finds_nothing()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);

        Assert.Equal((0, 0), await database.SearchCacheAtOnceAsync("usp_No_Such_Procedure"));
        Assert.Equal((0, 0), await database.SearchCacheAtOnceAsync("x]; DROP TABLE dbo.Users; --"));
        Assert.Equal((0, 0), await database.SearchCacheAtOnceAsync(Convert.ToHexString(new byte[32])));
        Assert.Equal(0, await database.CountUsersAsync());
    }
}
