namespace Http3Core.Protocol;

public sealed class QpackDynamicTable
{
    public int Count { get { lock (sync) return entries.Count; } }
    public int InsertCount { get { lock (sync) return insertCount; } }
    public int CurrentSize { get { lock (sync) return currentSize; } }
    public int MaximumCapacity { get; }
    public int Capacity { get { lock (sync) return capacity; } }
    
    public QpackDynamicTable(int maximumCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumCapacity);
        MaximumCapacity = maximumCapacity;
    }

    public void SetCapacity(int capacity)
    {
        lock (sync)
        {
            if (capacity < 0 || capacity > MaximumCapacity)
                throw new ArgumentOutOfRangeException(nameof(capacity));

            this.capacity = capacity;
            while (CurrentSize > capacity)
                EvictOldest();
        }
    }

    public void Insert(string name, string value)
    {
        int size = GetEntrySize(name, value);

        if (size > Capacity)
            throw new InvalidOperationException("Entry is larger than the dynamic table capacity.");

        while (currentSize + size > Capacity)
            EvictOldest();

        entries.Insert(0, new QpackHeaderField(name, value));

        currentSize += size;
        insertCount++;
    }

    public QpackHeaderField GetAbsolute(int absoluteIndex)
    {
        lock (sync)
        {
            if (absoluteIndex < 0 || absoluteIndex >= insertCount)
                throw new ArgumentOutOfRangeException(nameof(absoluteIndex));

            int relativeIndex = insertCount - 1 - absoluteIndex;
            if (relativeIndex >= entries.Count)
                throw new InvalidOperationException("The requested dynamic table entry has been evicted.");

            return entries[relativeIndex];
        }
    }

    public QpackHeaderField GetRelative(int relativeIndex)
    {
        lock (sync)
        {
            if (relativeIndex < 0 || relativeIndex >= entries.Count)
                throw new ArgumentOutOfRangeException(nameof(relativeIndex));

            return entries[relativeIndex];
        }
    }

    public QpackHeaderField GetRelative(int baseIndex, int relativeIndex)
    {
        lock (sync)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(baseIndex, 0);

            if (relativeIndex < 0 || relativeIndex >= baseIndex)
                throw new ArgumentOutOfRangeException(nameof(relativeIndex));

            int absoluteIndex = baseIndex - relativeIndex - 1;
            return GetAbsolute(absoluteIndex);
        }
    }

    public QpackHeaderField GetPostBase(int baseIndex, int postBaseIndex)
    {
        lock (sync)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(baseIndex, 0);

            if (postBaseIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(postBaseIndex));

            int absoluteIndex = checked(baseIndex + postBaseIndex);

            return GetAbsolute(absoluteIndex);
        }
    }

    void EvictOldest()
    {
        var entry = entries[^1];
        currentSize -= GetEntrySize(entry.Name, entry.Value);
        entries.RemoveAt(entries.Count - 1);
    }

    static int GetEntrySize(string name, string value) =>
        System.Text.Encoding.UTF8.GetByteCount(name) +
        System.Text.Encoding.UTF8.GetByteCount(value) + 32;
    
    
    readonly List<QpackHeaderField> entries = [];
    readonly object sync = new();
    int insertCount;
    int currentSize;
    int capacity;    
}