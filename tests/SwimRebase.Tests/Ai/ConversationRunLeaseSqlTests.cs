using System.Data.Common;
using Ai.Infrastructure;
using Ai.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace SwimRebase.Tests.Ai;

/// <summary>
/// The SQL the database lease would send, captured without a database. Each call must be one conditional UPDATE, which is what makes taking
/// the chat atomic across instances; how Postgres runs it under real concurrency is not shown here.
/// </summary>
public class ConversationRunLeaseSqlTests
{
    private sealed class Capture : DbCommandInterceptor
    {
        public List<string> Sql { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
        }
    }

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private static (ConversationRunLease Lease, Capture Capture) Lease()
    {
        var capture = new Capture();
        var services = new ServiceCollection();
        services.AddDbContext<AiDbContext>(options => options
            .UseNpgsql("Host=unused;Database=unused;Username=unused;Password=unused")
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(capture, new NoConnection()));
        var provider = services.BuildServiceProvider();
        return (new ConversationRunLease(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System), capture);
    }

    private static string Flat(string sql) => string.Join(' ', sql.Split((char[])['\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public async Task Taking_the_chat_is_one_update_that_only_succeeds_when_it_is_free_or_stale()
    {
        var (lease, capture) = Lease();

        Assert.True(await lease.TryAcquireAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None));

        var sql = Flat(Assert.Single(capture.Sql));
        Assert.StartsWith("UPDATE conversations", sql);
        Assert.Contains("active_run_id IS NULL OR c.active_run_heartbeat_at IS NULL OR c.active_run_heartbeat_at <", sql);
        Assert.Contains("stop_requested_at = NULL", sql);
    }

    [Fact]
    public async Task A_heartbeat_fails_once_a_stop_is_asked_for_or_the_run_lost_the_chat()
    {
        var (lease, capture) = Lease();

        await lease.HeartbeatAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);
        await lease.RequestStopAsync(Guid.NewGuid(), CancellationToken.None);
        await lease.ReleaseAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(3, capture.Sql.Count);
        var heartbeat = Flat(capture.Sql[0]);
        Assert.Contains("c.active_run_id = @", heartbeat);
        Assert.Contains("c.stop_requested_at IS NULL", heartbeat);
        Assert.Contains("c.active_run_id IS NOT NULL", Flat(capture.Sql[1]));
        Assert.Contains("c.active_run_id = @", Flat(capture.Sql[2]));
    }
}
