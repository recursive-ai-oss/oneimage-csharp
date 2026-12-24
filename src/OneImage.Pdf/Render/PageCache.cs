
namespace OneImage.Pdf.Render;

/// <summary>
/// The pages of one loaded document and what they keep between draws, bounded in bytes: over the limit, the pages drawn longest ago
/// are dropped. A dropped page is simply a <see cref="PageRender"/> nobody points to any more, so a draw that is still using it goes on
/// undisturbed, and the next draw makes a new one, which gives the same pixels. All members are safe to use from several threads.
/// </summary>
internal sealed class PageCache
{
    private readonly object _gate = new();
    private readonly Entry[] _entries;
    private readonly LinkedList<Entry> _order = new();
    private readonly long _maxBytes;
    private readonly Func<int, HashSet<(int Number, int Generation, string? Inline)>, PageRender> _create;
    private long _bytes;

    public PageCache(int count, long maxBytes, Func<int, HashSet<(int Number, int Generation, string? Inline)>, PageRender> create, object? fileOwner)
    {
        _entries = new Entry[count];
        for (int i = 0; i < count; i++)
        {
            _entries[i] = new Entry();
        }

        _maxBytes = maxBytes;
        _create = create;
        FileOwner = fileOwner;
    }

    /// <summary>What keeps the memory the document reads valid, when that memory is not the caller's own.</summary>
    public object? FileOwner { get; }

    /// <summary>The bytes the pages keep, as counted when each was last drawn.</summary>
    internal long Bytes
    {
        get
        {
            lock (_gate)
            {
                return _bytes;
            }
        }
    }

    /// <summary>The page to draw with. Every call is paired with a <see cref="Finish"/>.</summary>
    public PageRender Acquire(int index)
    {
        lock (_gate)
        {
            Entry e = _entries[index];
            e.Page ??= _create(index, e.Recorded);
            e.Drawing++;
            if (e.Node.List is not null)
            {
                _order.Remove(e.Node);
            }

            _order.AddLast(e.Node);
            return e.Page;
        }
    }

    /// <summary>Counts what the page keeps after a draw and drops old pages while the total is over the limit.</summary>
    public void Finish(int index, PageRender page)
    {
        lock (_gate)
        {
            Entry e = _entries[index];
            e.Drawing--;
            if (ReferenceEquals(e.Page, page))
            {
                long bytes = page.KeptBytes;
                _bytes += bytes - e.Bytes;
                e.Bytes = bytes;
            }

            // Not the newest, which the next region of the same render will want, and no page a draw is using.
            LinkedListNode<Entry>? node = _order.First;
            while (_bytes > _maxBytes && node is not null && node != _order.Last)
            {
                LinkedListNode<Entry>? next = node.Next;
                if (node.Value.Drawing == 0)
                {
                    Drop(node.Value);
                }

                node = next;
            }
        }
    }

    /// <summary>Drops one page now.</summary>
    public void Release(int index)
    {
        lock (_gate)
        {
            Drop(_entries[index]);
        }
    }

    private void Drop(Entry e)
    {
        // A page that failed keeps nothing but the failure, which saves doing the work that led to it again.
        if (e.Page is null || e.Page.Failed)
        {
            return;
        }

        _bytes -= e.Bytes;
        e.Bytes = 0;
        e.Page = null;
        _order.Remove(e.Node);
    }

    private sealed class Entry
    {
        public Entry() => Node = new LinkedListNode<Entry>(this);

        public LinkedListNode<Entry> Node { get; }

        // Images already reported as left out; kept when the page is dropped.
        public HashSet<(int Number, int Generation, string? Inline)> Recorded { get; } = new();

        public PageRender? Page;
        public long Bytes;
        public int Drawing;
    }
}
