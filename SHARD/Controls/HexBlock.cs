namespace SHARD.Controls;

/// <summary>
/// A block of bytes marked by its two ends from the hex view's right-click menu, as an exact way
/// to select a range across many rows. The ends can be set in either order; once both are set
/// they are kept in order (start ≤ end), so setting either one again adjusts the block from there.
/// Free of Avalonia types so it can be unit tested.
/// </summary>
public sealed class HexBlock
{
    public int? Start { get; private set; }
    public int? End   { get; private set; }

    public bool IsEmpty    => Start is null && End is null;
    public bool IsComplete => Start is not null && End is not null;

    /// <summary>The one end that has been set while waiting for the other, or null.</summary>
    public int? Pending => IsComplete ? null : Start ?? End;

    /// <summary>Whether <see cref="Pending"/> is the block's start (true) or its end (false).</summary>
    public bool PendingIsStart => Start is not null;

    public void SetStart(int offset)
    {
        Start = offset;
        Order();
    }

    public void SetEnd(int offset)
    {
        End = offset;
        Order();
    }

    public void Clear()
    {
        Start = null;
        End   = null;
    }

    // Swap the ends when the end is before the start, so the block always runs start → end
    // and setting either end again moves that side of it.
    private void Order()
    {
        if (Start is { } s && End is { } e && e < s)
            (Start, End) = (e, s);
    }
}
