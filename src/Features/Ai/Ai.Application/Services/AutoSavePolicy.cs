using Ai.Application.Interfaces;

namespace Ai.Application.Services;

/// <summary>
/// How much one reply may change without approval. One instance lasts for a run of the turn loop, however many model turns it takes, so a
/// model cannot get around a limit by making its calls one at a time.
/// </summary>
public sealed class AutoSavePolicy
{
    /// <summary>The most swims, over all its calls, that one reply may log without approval.</summary>
    public const int MaxCreatedPerReply = 10;

    /// <summary>The most records the one delete call, and the one restore call, of a reply may change without approval.</summary>
    public const int MaxPerRemovalCall = 10;

    private readonly Dictionary<AutoSaveKind, int> _used = [];

    /// <summary>True when a call changing <paramref name="count"/> records may run without approval; its share of the limit is then taken.</summary>
    public bool TryReserve(AutoSaveKind kind, int count)
    {
        if (count == 0)
        {
            return true;
        }

        var used = _used.GetValueOrDefault(kind);
        var allowed = kind switch
        {
            AutoSaveKind.Create => used + count <= MaxCreatedPerReply,
            AutoSaveKind.Edit => used == 0 && count == 1,
            AutoSaveKind.Delete or AutoSaveKind.Restore => used == 0 && count <= MaxPerRemovalCall,
            _ => false,
        };
        if (allowed)
        {
            _used[kind] = used + count;
        }

        return allowed;
    }

    /// <summary>Gives back what a call that failed had reserved, so putting it right does not need approval.</summary>
    public void Release(AutoSaveKind kind, int count) => _used[kind] = Math.Max(_used.GetValueOrDefault(kind) - count, 0);
}
