using Microsoft.EntityFrameworkCore;
using Sessions.Application.Interfaces;
using Sessions.Domain.Models;

namespace Sessions.Infrastructure.Repositories;

/// <summary>Pure query/tracking against <see cref="SessionsDbContext"/> - no SaveChanges.</summary>
public sealed class ParachuteSizeRepository(SessionsDbContext db) : IParachuteSizeRepository
{
    public async Task<IReadOnlyList<ParachuteSize>> ListAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.ParachuteSizes.AsNoTracking().Where(s => s.OwnerId == userId).OrderBy(s => s.NormalizedName).ToListAsync(cancellationToken);

    public async Task<ParachuteSize?> FindAsync(Guid userId, Guid id, CancellationToken cancellationToken) =>
        await db.ParachuteSizes.FirstOrDefaultAsync(s => s.OwnerId == userId && s.Id == id, cancellationToken);

    public void Add(ParachuteSize size) => db.ParachuteSizes.Add(size);

    public void Remove(ParachuteSize size) => db.ParachuteSizes.Remove(size);
}
