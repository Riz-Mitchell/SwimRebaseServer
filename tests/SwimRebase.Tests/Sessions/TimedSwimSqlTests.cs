using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Sessions.Application.Services;
using Sessions.Domain.Models;
using Sessions.Infrastructure;
using Sessions.Infrastructure.Repositories;

namespace SwimRebase.Tests.Sessions;

/// <summary>
/// The SQL the real repository and eraser would send, captured without a database: opening the connection and running each command are
/// suppressed. It shows the queries translate and where the deleted-swim filter applies; it does not show how Postgres runs them.
/// </summary>
public class TimedSwimSqlTests
{
    private sealed class Capture : DbCommandInterceptor
    {
        public List<string> Sql { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader()));
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
        }
    }

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private static (SessionsDbContext Db, Capture Capture) Context()
    {
        var capture = new Capture();
        var options = new DbContextOptionsBuilder<SessionsDbContext>()
            .UseNpgsql("Host=unused;Database=unused;Username=unused;Password=unused")
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(capture, new NoConnection())
            // EF's warning for a filtered row that others require: a deleted swim must not strand a query that starts from its resistances.
            .ConfigureWarnings(w => w.Throw(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning))
            .Options;
        return (new SessionsDbContext(options), capture);
    }

    /// <summary>The condition itself, not the column, which every query selects.</summary>
    private const string LiveOnly = "deleted_at IS NULL";

    [Fact]
    public async Task Ordinary_reads_leave_deleted_swims_out()
    {
        var (db, capture) = Context();
        var repo = new TimedSwimRepository(db);
        var user = Guid.NewGuid();

        await repo.FindAsync(user, Guid.NewGuid(), default);
        await repo.FindForUpdateAsync(user, Guid.NewGuid(), default);
        await repo.ListAsync(user, new TimedSwimFilter(null, null, null, null, null, null, null, null, null, null), default);
        await repo.ListRecentAsync(user, new RecentTimedSwimsQuery(Dist: 25, Stroke: Stroke.Free), default);

        Assert.Equal(4, capture.Sql.Count);
        Assert.All(capture.Sql, sql => Assert.Contains(LiveOnly, sql));
    }

    [Fact]
    public async Task Restore_and_repeat_lookups_see_deleted_swims()
    {
        var (db, capture) = Context();
        var repo = new TimedSwimRepository(db);
        var user = Guid.NewGuid();

        await repo.FindManyIncludingDeletedAsync(user, [Guid.NewGuid()], default);
        await repo.FindBySourceKeyAsync(user, "chat:toolu_1", default);
        await repo.ListRecentAsync(user, new RecentTimedSwimsQuery(Deleted: true), default);

        Assert.Equal(3, capture.Sql.Count);
        Assert.All(capture.Sql, sql => Assert.DoesNotContain(LiveOnly, sql));
        Assert.All(capture.Sql, sql => Assert.Contains("owner_id", sql));
        Assert.Contains("deleted_at IS NOT NULL", capture.Sql[2]);
    }

    [Fact]
    public async Task Erasing_an_account_removes_deleted_swims_too()
    {
        var (db, capture) = Context();

        await new SessionsUserDataEraser(db).EraseAsync(Guid.NewGuid(), default);

        var swims = Assert.Single(capture.Sql, sql => sql.Contains("DELETE FROM timed_swims"));
        Assert.DoesNotContain("deleted_at", swims);
    }
}
