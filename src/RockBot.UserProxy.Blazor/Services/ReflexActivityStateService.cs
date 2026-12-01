using RockBot.UserProxy;

namespace RockBot.UserProxy.Blazor.Services;

/// <summary>
/// Holds a bounded, newest-first feed of <see cref="ReflexFiredEvent"/>s, independent of any
/// chat session — "a view onto what is effectively a background consciousness"
/// (<c>design/cognitive-tiers.md</c>, "Visibility"). Deliberately not folded into
/// <see cref="ChatStateService"/>: that service's state is per-turn and per-session; a
/// stimulus-triggered fire has neither.
/// </summary>
public sealed class ReflexActivityStateService(int capacity = 200)
{
    private readonly List<ReflexFiredEvent> _events = [];
    private readonly Dictionary<(string SkillName, string Filename), ReflexApprovalRequestedEvent> _pending = [];
    private readonly object _lock = new();

    public event Action? OnStateChanged;

    /// <summary>Newest-first snapshot of the feed.</summary>
    public IReadOnlyList<ReflexFiredEvent> Events
    {
        get { lock (_lock) return _events.ToList(); }
    }

    /// <summary>
    /// Mutating-tier wisp candidates currently awaiting a human approve/reject decision, keyed by
    /// (SkillName, Filename). Deliberately a dictionary, not a bounded append-only list like
    /// <see cref="Events"/>: this is current state to show/remove, not a historical log to append
    /// to — Task 5's transition guard means a given candidate only ever gets broadcast once while
    /// it's pending. See <c>design/wisp-risk-tiered-promotion.md</c>.
    /// </summary>
    public IReadOnlyCollection<ReflexApprovalRequestedEvent> PendingApprovals
    {
        get { lock (_lock) return _pending.Values.ToList(); }
    }

    public void Append(ReflexFiredEvent evt)
    {
        lock (_lock)
        {
            _events.Insert(0, evt);
            if (_events.Count > capacity)
                _events.RemoveRange(capacity, _events.Count - capacity);
        }
        OnStateChanged?.Invoke();
    }

    public void AddPending(ReflexApprovalRequestedEvent evt)
    {
        lock (_lock) _pending[(evt.SkillName, evt.Filename)] = evt;
        OnStateChanged?.Invoke();
    }

    public void RemovePending(string skillName, string filename)
    {
        lock (_lock) _pending.Remove((skillName, filename));
        OnStateChanged?.Invoke();
    }
}
