using System;
using System.Threading;

namespace SilverPinesCoop.Net.Core
{
    /// <summary>
    /// Bounded lock-free single-producer / single-consumer ring (port of Vespera's SpscQueue&lt;T&gt;). Capacity is
    /// rounded up to a power of two. Exactly one thread may call <see cref="TryEnqueue"/> and exactly one (other) thread
    /// <see cref="TryDequeue"/>; <see cref="Count"/> is an estimate from any thread.
    /// Head and tail sit on their own cache lines so producer and consumer do not false-share.
    /// </summary>
    public sealed class SpscQueue<T>
    {
        private readonly T[] _slots;
        private readonly long _mask;
        private PaddedLong _head;   // next slot to read  (consumer writes)
        private PaddedLong _tail;   // next slot to write (producer writes)

        public SpscQueue(int capacity)
        {
            if (capacity < 2)
                capacity = 2;
            var size = 1;
            while (size < capacity)
                size <<= 1;
            _slots = new T[size];
            _mask = size - 1;
        }

        public int Capacity => _slots.Length;

        public int Count => (int)Math.Max(0, Volatile.Read(ref _tail.Value) - Volatile.Read(ref _head.Value));

        public bool TryEnqueue(T item)
        {
            var tail = _tail.Value;   // only the producer writes it
            if (tail - Volatile.Read(ref _head.Value) >= _slots.Length)
                return false;
            _slots[tail & _mask] = item;
            Volatile.Write(ref _tail.Value, tail + 1);   // publish the slot
            return true;
        }

        public bool TryDequeue(out T item)
        {
            var head = _head.Value;   // only the consumer writes it
            if (head >= Volatile.Read(ref _tail.Value))
            {
                item = default;
                return false;
            }
            var index = head & _mask;
            item = _slots[index];
            _slots[index] = default;   // drop the reference for the GC
            Volatile.Write(ref _head.Value, head + 1);
            return true;
        }
    }

    /// <summary>A long alone on its 64-byte cache line (outside the generic: generic types cannot have explicit layout).</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 128)]
    internal struct PaddedLong
    {
        [System.Runtime.InteropServices.FieldOffset(64)] public long Value;
    }
}
