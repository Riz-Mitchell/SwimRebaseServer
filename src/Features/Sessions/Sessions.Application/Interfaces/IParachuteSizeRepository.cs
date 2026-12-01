using Sessions.Domain.Models;

namespace Sessions.Application.Interfaces;

/// <summary>Pure query/tracking - no SaveChanges (see <see cref="Shared.Application.IUnitOfWork"/>).</summary>
public interface IParachuteSizeRepository
{
    /// <summary>The swimmer's own sizes, by name ignoring case.</summary>
    Task<IReadOnlyList<ParachuteSize>> ListAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Tracked, so it can be edited. Null if the size belongs to someone else.</summary>
    Task<ParachuteSize?> FindAsync(Guid userId, Guid id, CancellationToken cancellationToken);

    void Add(ParachuteSize size);

    void Remove(ParachuteSize size);
}
