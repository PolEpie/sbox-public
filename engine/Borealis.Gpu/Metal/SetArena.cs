namespace Borealis.Gpu.Metal;

/// <summary>
/// Where a descriptor set lives: <see cref="IdCount"/> 8-byte words (<see cref="LayoutRecord.Words"/> of them) at <see cref="Offset"/> in a
/// shared-storage buffer.
/// </summary>
internal readonly record struct SetSlice( nint Buffer, nint Mapped, long Offset, int IdCount, ulong Base )
{
	/// <summary>Whether it names memory.</summary>
	public bool IsValid => Buffer != 0;

	/// <summary>Where it's mapped on the CPU.</summary>
	public unsafe ulong* Words => (ulong*)(Mapped + (nint)Offset);

	/// <summary>Where it is on the GPU.</summary>
	public ulong Address => Base + (ulong)Offset;
}

/// <summary>
/// The argument buffers of persistent binding sets: slices of 1 MiB shared-storage buffers the device owns, bump allocated,
/// with a free list per size so a destroyed set's slice is the next set's. Slices are kept 16-byte aligned.
/// </summary>
internal sealed class SetArena( Device device ) : IDisposable
{
	const long ChunkBytes = 1 << 20;

	readonly record struct Chunk( nint Buffer, nint Mapped, long Size, ulong Base );

	readonly List<Chunk> chunks = new();
	readonly Dictionary<int, Stack<SetSlice>> free = new();
	long used = ChunkBytes;

	/// <summary>A slice of <paramref name="idCount"/> words, zeroed.</summary>
	public unsafe SetSlice Allocate( int idCount )
	{
		lock ( chunks )
		{
			if ( free.TryGetValue( idCount, out var spare ) && spare.TryPop( out var slice ) )
			{
				new Span<byte>( (void*)(slice.Mapped + (nint)slice.Offset), idCount * 8 ).Clear();
				return slice;
			}

			var bytes = Math.Max( (idCount * 8L + 15) & ~15L, 16 );
			if ( bytes > ChunkBytes )
			{
				// A set bigger than a chunk has one of its own
				var (own, mapped) = device.MakeSharedBuffer( bytes, "Binding set" );
				var ownBase = (ulong)ObjC.Send( own, Sel.gpuAddress );
				chunks.Add( new Chunk( own, mapped, bytes, ownBase ) );
				return new SetSlice( own, mapped, 0, idCount, ownBase );
			}

			if ( used + bytes > ChunkBytes )
			{
				var (chunk, mapped) = device.MakeSharedBuffer( ChunkBytes, "Binding sets" );
				chunks.Add( new Chunk( chunk, mapped, ChunkBytes, (ulong)ObjC.Send( chunk, Sel.gpuAddress ) ) );
				used = 0;
			}

			var last = chunks[^1];
			var offset = used;
			used += bytes;
			return new SetSlice( last.Buffer, last.Mapped, offset, idCount, last.Base );
		}
	}

	/// <summary>Give a slice back for the next set of its size.</summary>
	public void Free( in SetSlice slice )
	{
		if ( !slice.IsValid ) return;
		lock ( chunks )
		{
			if ( !free.TryGetValue( slice.IdCount, out var spare ) ) free[slice.IdCount] = spare = new();
			spare.Push( slice );
		}
	}

	/// <summary>Free the chunks.</summary>
	public void Dispose()
	{
		lock ( chunks )
		{
			foreach ( var chunk in chunks ) device.FreeSharedBuffer( chunk.Buffer );
			chunks.Clear();
			free.Clear();
		}
	}
}
