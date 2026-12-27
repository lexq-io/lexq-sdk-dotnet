namespace LexQ;

/// <summary>How a call that went through the breaker ended.</summary>
internal enum BreakerNote
{
    /// <summary>The call sent nothing or was canceled, which says nothing about LexQ.</summary>
    Nothing,

    /// <summary>
    /// The call ended in a way that counts: as a deadline, timeout, or connection failure, or on a 5xx
    /// answer without P-003.
    /// </summary>
    Failed,

    /// <summary>The call got an answer that does not count.</summary>
    Answered,
}

/// <summary>
/// Counts calls, opens when enough of them fail in a row, and after a cool-down lets one trial call
/// through. It is safe to use from many threads at once.
/// </summary>
internal sealed class Breaker(int threshold, TimeSpan cooldown, TimeProvider clock)
{
    private readonly Lock _lock = new();
    private int _count;
    // Whether calls skip the network, and when the breaker last opened.
    private bool _open;
    private long _openedAt;
    // Whether the trial call is running.
    private bool _trying;

    /// <summary>
    /// A call's permission to go through the breaker. IsTrial is true for the one call that tests LexQ
    /// after the cool-down.
    /// </summary>
    internal readonly record struct Ticket(bool IsTrial);

    /// <summary>Returns a ticket for a call that may go through, or null while the breaker is open.</summary>
    internal Ticket? Enter()
    {
        lock (_lock)
        {
            if (!_open)
            {
                return new Ticket(IsTrial: false);
            }
            if (_trying || clock.GetElapsedTime(_openedAt) < cooldown)
            {
                return null;
            }
            _trying = true;
            return new Ticket(IsTrial: true);
        }
    }

    /// <summary>Notes how the call with this ticket ended.</summary>
    internal void Leave(Ticket ticket, BreakerNote note)
    {
        lock (_lock)
        {
            if (ticket.IsTrial)
            {
                // Without a note, the trial is free again for a later call.
                _trying = false;
            }
            switch (note)
            {
                case BreakerNote.Answered:
                    _count = 0;
                    if (ticket.IsTrial)
                    {
                        _open = false;
                    }
                    break;
                case BreakerNote.Failed when ticket.IsTrial:
                    _openedAt = clock.GetTimestamp();
                    break;
                case BreakerNote.Failed:
                    _count++;
                    if (!_open && _count >= threshold)
                    {
                        _open = true;
                        _openedAt = clock.GetTimestamp();
                    }
                    break;
                default:
                    break;
            }
        }
    }
}
