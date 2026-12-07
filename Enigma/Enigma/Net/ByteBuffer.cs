using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Enigma.Net;

/// <summary>
/// A growable byte buffer on the pinned object heap, so the same memory can be handed to recv/send
/// without copying or pinning. All offsets used by callers are relative to <see cref="Start"/>.
/// </summary>
internal sealed unsafe class ByteBuffer : IBufferWriter<byte>
{
    private readonly int _initial;
    private readonly int _maxRetained;
    private byte[] _array;
    private byte* _ptr;

    public int Start;
    public int End;

    public ByteBuffer(int initial = 4096, int maxRetained = 256 * 1024)
    {
        _initial = initial;
        _maxRetained = maxRetained;
        _array = null!;
        Allocate(initial);
    }

    public int Length => End - Start;

    public int Room => _array.Length - End;

    public byte[] Array => _array;

    public byte* Head => _ptr + Start;

    public byte* Tail => _ptr + End;

    public Span<byte> Written => new(_array, Start, End - Start);

    private void Allocate(int size)
    {
        _array = GC.AllocateUninitializedArray<byte>(size, pinned: true);
        _ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_array));
    }

    /// <summary>Makes sure at least <paramref name="min"/> bytes can be written at <see cref="End"/>.</summary>
    public void Reserve(int min)
    {
        if (_array.Length - End >= min)
        {
            return;
        }

        int length = Length;
        if (Start > 0 && _array.Length - length >= min)
        {
            Buffer.BlockCopy(_array, Start, _array, 0, length);
            Start = 0;
            End = length;
            return;
        }

        long wanted = Math.Max((long)_array.Length * 2, (long)length + min);
        if (wanted > Array_MaxLength)
        {
            throw new InvalidOperationException($"buffer would need {wanted:N0} bytes, which is more than a single array can hold");
        }

        byte[] old = _array;
        Allocate((int)wanted);
        Buffer.BlockCopy(old, Start, _array, 0, length);
        Start = 0;
        End = length;
    }

    private const int Array_MaxLength = 0x7FFFFFC7;

    public void Commit(int count) => End += count;

    public void Consume(int count)
    {
        Start += count;
        if (Start >= End)
        {
            Clear();
        }
    }

    public void Clear()
    {
        Start = End = 0;
        if (_array.Length > _maxRetained)
        {
            Allocate(_initial);
        }
    }

    // IBufferWriter<byte>
    public void Advance(int count) => End += count;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Reserve(Math.Max(sizeHint, 1));
        return new Memory<byte>(_array, End, _array.Length - End);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Reserve(Math.Max(sizeHint, 1));
        return new Span<byte>(_array, End, _array.Length - End);
    }
}
