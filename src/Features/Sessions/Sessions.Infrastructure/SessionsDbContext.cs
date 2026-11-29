using Microsoft.EntityFrameworkCore;
using Sessions.Domain.Models;

namespace Sessions.Infrastructure;

public sealed class SessionsDbContext(DbContextOptions<SessionsDbContext> options) : DbContext(options)
{
    public DbSet<Session> Sessions => Set<Session>();

    public DbSet<SessionFact> SessionFacts => Set<SessionFact>();

    public DbSet<TimedSwim> TimedSwims => Set<TimedSwim>();

    public DbSet<TimedSwimResistance> TimedSwimResistances => Set<TimedSwimResistance>();

    public DbSet<ParachuteSize> ParachuteSizes => Set<ParachuteSize>();

    public DbSet<SessionPreferences> SessionPreferences => Set<SessionPreferences>();

    public DbSet<UserEffortTerm> UserEffortTerms => Set<UserEffortTerm>();

    public DbSet<CustomMetric> CustomMetrics => Set<CustomMetric>();

    public DbSet<UserSessionStats> SessionStats => Set<UserSessionStats>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(SessionsDbContext).Assembly);
    }
}
