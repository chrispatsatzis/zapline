namespace Zapline.App.Stats;

/// <summary>Fixed-capacity FIFO of doubles for sparklines (newest last). Not thread-safe: UI thread only.</summary>
public sealed class RingBuffer(int capacity)
{
    private readonly double[] _items = new double[capacity];
    private int _start;

    public int Count { get; private set; }

    public int Capacity => _items.Length;

    public double this[int index] => _items[(_start + index) % _items.Length];

    public double Last => Count == 0 ? 0 : this[Count - 1];

    public double Max
    {
        get
        {
            var max = double.MinValue;
            for (var i = 0; i < Count; i++)
            {
                max = Math.Max(max, this[i]);
            }

            return Count == 0 ? 0 : max;
        }
    }

    public double Min
    {
        get
        {
            var min = double.MaxValue;
            for (var i = 0; i < Count; i++)
            {
                min = Math.Min(min, this[i]);
            }

            return Count == 0 ? 0 : min;
        }
    }

    public void Add(double value)
    {
        if (Count < _items.Length)
        {
            _items[(_start + Count) % _items.Length] = value;
            Count++;
        }
        else
        {
            _items[_start] = value;
            _start = (_start + 1) % _items.Length;
        }
    }

    public void Clear()
    {
        _start = 0;
        Count = 0;
    }

    public double[] ToArray()
    {
        var copy = new double[Count];
        for (var i = 0; i < Count; i++)
        {
            copy[i] = this[i];
        }

        return copy;
    }
}
