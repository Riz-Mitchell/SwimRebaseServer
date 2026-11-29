using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sessions.Application.Interfaces;
using Sessions.Domain.Calculations;
using Sessions.Domain.Models;
using Shared.Application;

namespace Sessions.Application.Services;

/// <summary>A size to save, or what an edit replaces one with.</summary>
public sealed record ParachuteSizeRequest(string? Name, decimal WidthCm, decimal HeightCm);

public sealed record ParachuteSizeView(Guid Id, string Name, decimal WidthCm, decimal HeightCm, decimal AreaCm2)
{
    public static ParachuteSizeView From(ParachuteSize s) => new(s.Id, s.Name, s.WidthCm, s.HeightCm, s.WidthCm * s.HeightCm);
}

/// <summary>The size cannot be saved. The message lists what to fix.</summary>
public sealed class InvalidParachuteSizeException(IReadOnlyList<string> problems)
    : Exception($"The parachute size is not valid: {string.Join("; ", problems)}.")
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>The parachute sizes a swimmer saves to pick from. Every read and write is scoped to the owner.</summary>
public sealed class ParachuteSizeService(
    IParachuteSizeRepository sizes,
    [FromKeyedServices(SessionsKeys.UnitOfWork)] IUnitOfWork unitOfWork,
    ILogger<ParachuteSizeService>? logger = null)
{
    private readonly ILogger<ParachuteSizeService> _logger = logger ?? NullLogger<ParachuteSizeService>.Instance;

    public const int MaxSizes = 20;

    public const int MaxNameLength = 40;

    public async Task<IReadOnlyList<ParachuteSizeView>> ListAsync(Guid userId, CancellationToken cancellationToken)
    {
        var found = await sizes.ListAsync(userId, cancellationToken);
        _logger.LogDebug("[{ClassName}] Listed {Count} parachute size(s) for user {UserId}", nameof(ParachuteSizeService), found.Count, userId);
        return found.Select(ParachuteSizeView.From).ToList();
    }

    /// <exception cref="InvalidParachuteSizeException">The size is not usable, its name is taken, or the swimmer is at the limit.</exception>
    public async Task<ParachuteSizeView> CreateAsync(Guid userId, ParachuteSizeRequest request, CancellationToken cancellationToken)
    {
        var name = Validate(userId, request);
        var existing = await sizes.ListAsync(userId, cancellationToken);
        if (existing.Count >= MaxSizes)
        {
            throw Rejected(userId, [$"you can save up to {MaxSizes} parachute sizes; remove one first"]);
        }

        CheckNameIsFree(userId, existing, name, null);

        var size = new ParachuteSize { Id = Guid.NewGuid(), OwnerId = userId };
        Apply(size, name, request);
        sizes.Add(size);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Saved parachute size {SizeId} for user {UserId}", nameof(ParachuteSizeService), size.Id, userId);
        return ParachuteSizeView.From(size);
    }

    /// <returns>Null when the swimmer has no such size.</returns>
    /// <exception cref="InvalidParachuteSizeException">The size is not usable or its name is taken.</exception>
    public async Task<ParachuteSizeView?> UpdateAsync(Guid userId, Guid id, ParachuteSizeRequest request, CancellationToken cancellationToken)
    {
        var name = Validate(userId, request);
        if (await sizes.FindAsync(userId, id, cancellationToken) is not { } size)
        {
            _logger.LogWarning("[{ClassName}] User {UserId} tried to update parachute size {SizeId}, which does not exist for them", nameof(ParachuteSizeService), userId, id);
            return null;
        }

        CheckNameIsFree(userId, await sizes.ListAsync(userId, cancellationToken), name, id);
        Apply(size, name, request);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Updated parachute size {SizeId} for user {UserId}", nameof(ParachuteSizeService), id, userId);
        return ParachuteSizeView.From(size);
    }

    public async Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken cancellationToken)
    {
        if (await sizes.FindAsync(userId, id, cancellationToken) is not { } size)
        {
            _logger.LogWarning("[{ClassName}] User {UserId} tried to delete parachute size {SizeId}, which does not exist for them", nameof(ParachuteSizeService), userId, id);
            return false;
        }

        sizes.Remove(size);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Deleted parachute size {SizeId} for user {UserId}", nameof(ParachuteSizeService), id, userId);
        return true;
    }

    /// <returns>The trimmed name.</returns>
    private string Validate(Guid userId, ParachuteSizeRequest request)
    {
        var name = request.Name?.Trim() ?? "";
        var problems = new List<string>();
        if (name.Length == 0) problems.Add("name is required");
        if (name.Length > MaxNameLength) problems.Add($"name can be at most {MaxNameLength} characters");
        if (MeasureRules.Problem("widthCm", request.WidthCm) is { } width) problems.Add(width);
        if (MeasureRules.Problem("heightCm", request.HeightCm) is { } height) problems.Add(height);
        return problems.Count > 0 ? throw Rejected(userId, problems) : name;
    }

    private void CheckNameIsFree(Guid userId, IReadOnlyList<ParachuteSize> existing, string name, Guid? ignoring)
    {
        var normalized = Normalize(name);
        if (existing.Any(s => s.Id != ignoring && s.NormalizedName == normalized))
        {
            throw Rejected(userId, ["you already have a parachute size with that name"]);
        }
    }

    private InvalidParachuteSizeException Rejected(Guid userId, IReadOnlyList<string> problems)
    {
        _logger.LogWarning("[{ClassName}] Rejected parachute size from user {UserId}: {Problems}", nameof(ParachuteSizeService), userId, string.Join("; ", problems));
        return new InvalidParachuteSizeException(problems);
    }

    private static void Apply(ParachuteSize size, string name, ParachuteSizeRequest request)
    {
        size.Name = name;
        size.NormalizedName = Normalize(name);
        size.WidthCm = request.WidthCm;
        size.HeightCm = request.HeightCm;
    }

    private static string Normalize(string name) => name.ToLowerInvariant();
}
