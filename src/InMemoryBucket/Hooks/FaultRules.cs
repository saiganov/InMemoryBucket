using InMemoryBucket.Core;

namespace InMemoryBucket.Hooks;

/// <summary>What a matching rule does to the request.</summary>
public abstract record FaultAction
{
    /// <summary>Answer with a real S3 error response; the SDK raises its usual exception for the code.</summary>
    public sealed record Error(S3ErrorCode Code, string? Message = null) : FaultAction;

    /// <summary>Wait before handling the request normally; later rules still apply.</summary>
    public sealed record Delay(TimeSpan Duration) : FaultAction;

    /// <summary>Throw from the HTTP handler, which the client sees as a transport failure, not an S3 error.</summary>
    public sealed record Throw(Exception Exception) : FaultAction;

    /// <summary>
    /// Run the operation as usual, so a write is stored, then throw from the HTTP handler instead of answering:
    /// the client sees a transport failure for a request that actually succeeded, as when a connection drops after S3 committed the write.
    /// </summary>
    public sealed record ThrowAfter(Exception Exception) : FaultAction;

    /// <summary>
    /// Run the operation as usual, then send only the first <see cref="Length"/> bytes of a successful (2xx) response body while
    /// Content-Length still declares the full length, and break the connection: reading the body fails after that many bytes,
    /// as when a download is cut off. A body of <see cref="Length"/> bytes or fewer is sent unchanged.
    /// </summary>
    public sealed record Truncate(long Length) : FaultAction;
}

/// <summary>
/// A predicate over the incoming request plus an action. <see cref="Remaining"/> counts down for rules that fire a limited
/// number of times; null means forever.
/// </summary>
public sealed class FaultRule
{
    private int _remaining;

    /// <summary>Creates a rule; add it with <see cref="FaultRules.Add"/>.</summary>
    /// <param name="predicate">Which requests the rule applies to.</param>
    /// <param name="action">What happens to a matching request.</param>
    /// <param name="times">How many matching requests the rule fires for; null means every one.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="times"/> is less than 1.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is a <see cref="FaultAction.Truncate"/> with a negative length.</exception>
    public FaultRule(Func<RecordedRequest, bool> predicate, FaultAction action, int? times = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(action);
        if (action is FaultAction.Truncate { Length: < 0 })
        {
            throw new ArgumentOutOfRangeException(nameof(action), "A truncated body keeps zero or more bytes.");
        }

        if (times is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(times), "A rule fires at least once.");
        }

        Predicate = predicate;
        Action = action;
        _remaining = times ?? -1;
    }

    /// <summary>Which requests the rule applies to.</summary>
    public Func<RecordedRequest, bool> Predicate { get; }

    /// <summary>What happens to a matching request.</summary>
    public FaultAction Action { get; }

    /// <summary>How many more times the rule fires; 0 when used up, null for a rule without a limit.</summary>
    public int? Remaining => _remaining < 0 ? null : _remaining;

    /// <summary>True when the rule matches and still has a firing left; consumes one firing for limited rules.</summary>
    internal bool TryFire(RecordedRequest request)
    {
        if (_remaining == 0 || !Predicate(request))
        {
            return false;
        }

        if (_remaining > 0)
        {
            var left = Interlocked.Decrement(ref _remaining);
            if (left < 0)
            {
                Interlocked.Exchange(ref _remaining, 0);
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Fault injection. Rules are checked in the order they were added, before the operation touches the store.
/// A Delay rule waits and lets evaluation continue; the first Error, Throw or ThrowAfter rule ends it. Error and Throw answer
/// instead of the store, so nothing changes; ThrowAfter lets the operation run and then throws instead of answering.
/// Truncate rules do not end evaluation: after the operation the first matching one cuts the body, and it uses up a firing
/// only when there was a body to cut (not for errors, HEAD or a body no longer than the rule's length).
/// Each server has its own rules, so tests that run in parallel against separate servers do not see each other's faults.
/// </summary>
public sealed class FaultRules
{
    private readonly object _gate = new();
    private List<FaultRule> _rules = [];

    /// <summary>A snapshot of the rules, in the order they are checked.</summary>
    public IReadOnlyList<FaultRule> Rules => _rules.AsReadOnly();

    /// <summary>Adds a rule after the existing ones.</summary>
    /// <param name="rule">The rule.</param>
    /// <returns>The same rule, to pass to <see cref="Remove"/> later.</returns>
    public FaultRule Add(FaultRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        lock (_gate)
        {
            _rules = [.. _rules, rule];
        }

        return rule;
    }

    /// <summary>Fail the first matching request once with an S3 error, then step aside.</summary>
    public FaultRule Once(Func<RecordedRequest, bool> predicate, S3ErrorCode code, string? message = null)
        => Add(new FaultRule(predicate, new FaultAction.Error(code, message), times: 1));

    /// <summary>Fail the first <paramref name="count"/> matching requests with an S3 error.</summary>
    public FaultRule Times(int count, Func<RecordedRequest, bool> predicate, S3ErrorCode code, string? message = null)
        => Add(new FaultRule(predicate, new FaultAction.Error(code, message), times: count));

    /// <summary>Fail every matching request with an S3 error until <see cref="Remove"/> or <see cref="Clear"/>.</summary>
    public FaultRule Always(Func<RecordedRequest, bool> predicate, S3ErrorCode code, string? message = null)
        => Add(new FaultRule(predicate, new FaultAction.Error(code, message)));

    /// <summary>Delay matching requests, every one or the first <paramref name="times"/>. The wait honours cancellation and <see cref="InMemoryBucketOptions.TimeProvider"/>.</summary>
    public FaultRule Delay(Func<RecordedRequest, bool> predicate, TimeSpan duration, int? times = null)
        => Add(new FaultRule(predicate, new FaultAction.Delay(duration), times));

    /// <summary>Throw <paramref name="exception"/> from the handler for matching requests, every one or the first <paramref name="times"/>: a connection reset, a timeout, anything the SDK treats as a transport failure.</summary>
    public FaultRule Throw(Func<RecordedRequest, bool> predicate, Exception exception, int? times = null)
        => Add(new FaultRule(predicate, new FaultAction.Throw(exception), times));

    /// <summary>
    /// Let matching requests run, so writes are stored, then throw <paramref name="exception"/> from the handler instead of answering,
    /// every one or the first <paramref name="times"/>: the client loses the confirmation of a write that happened.
    /// </summary>
    public FaultRule ThrowAfter(Func<RecordedRequest, bool> predicate, Exception exception, int? times = null)
        => Add(new FaultRule(predicate, new FaultAction.ThrowAfter(exception), times));

    /// <summary>
    /// Cut the body of matching successful responses after <paramref name="length"/> bytes while Content-Length keeps the full length,
    /// every one or the first <paramref name="times"/> that have a longer body: reading the body fails part way, as with a dropped download.
    /// Responses it leaves alone (errors, HEAD, short bodies) do not count against <paramref name="times"/>, and later rules still apply.
    /// </summary>
    public FaultRule Truncate(Func<RecordedRequest, bool> predicate, long length, int? times = null)
        => Add(new FaultRule(predicate, new FaultAction.Truncate(length), times));

    /// <summary>Removes a rule.</summary>
    /// <param name="rule">A rule returned by one of the add methods.</param>
    /// <returns>True when the rule was present.</returns>
    public bool Remove(FaultRule rule)
    {
        lock (_gate)
        {
            if (!_rules.Contains(rule))
            {
                return false;
            }

            _rules = _rules.Where(r => !ReferenceEquals(r, rule)).ToList();
            return true;
        }
    }

    /// <summary>Removes every rule. <see cref="InMemoryBucketServer.Reset"/> does this too.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _rules = [];
        }
    }

    /// <summary>
    /// Applies matching rules: awaits delays, returns the terminal action if any. Matching Truncate rules are not terminal and
    /// are not used up here: they come back in <paramref name="truncates"/>, in order, for the pipeline to fire once it knows
    /// the response has a body to cut.
    /// </summary>
    internal async ValueTask<FaultAction?> ApplyAsync(RecordedRequest request, TimeProvider clock, Action<FaultRule> truncates, CancellationToken cancellationToken)
    {
        var rules = _rules;
        if (rules.Count == 0)
        {
            return null;
        }

        foreach (var rule in rules)
        {
            if (rule.Action is FaultAction.Truncate)
            {
                if (rule.Remaining != 0 && rule.Predicate(request))
                {
                    truncates(rule);
                }

                continue;
            }

            if (!rule.TryFire(request))
            {
                continue;
            }

            if (rule.Action is FaultAction.Delay delay)
            {
                await Task.Delay(delay.Duration, clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return rule.Action;
        }

        return null;
    }
}
