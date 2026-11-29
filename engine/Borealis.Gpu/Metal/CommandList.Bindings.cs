using Borealis.Gpu.Metal;

namespace Borealis.Gpu;

public sealed unsafe partial class CommandList
{
	// Argument buffers bind at their set number (0 to 5), push constants at 6, dynamic offsets at 7 (MetalAbi).
	// Per-set state is shared by both bind points; dirty bits are per bind point: bits 0 to 5 are the sets, bit 6 the dynamic
	// offsets, bit 7 the push constants. A new encoder marks everything dirty, so state is re-applied before each draw or dispatch.
	const int MaxDynamicOffsets = 16;
	const int DirtyDynamic = 1 << 6, DirtyPush = 1 << 7, DirtyAll = 0xFF;

	readonly int[] dirty = new int[2];
	int lastBindPoint = -1;

	// Caller sets 0 to 3: the argument buffer each binds and where in it, and its dynamic offsets
	readonly nint[] setBuffer = new nint[4];
	readonly long[] setPosition = new long[4];
	readonly int[] dynamicCounts = new int[4];
	readonly uint[] dynamicOffsets = new uint[4 * MaxDynamicOffsets];

	// The view set (ShaderAbi.ViewSet), bound beside the bindless set (set 4, which is always the device's bindless buffer)
	BindingSetHandle viewSet;

	// Push constants, shared by both bind points and written by PushConstants
	readonly byte[] pushConstants = new byte[ShaderAbi.PushConstantSize];

	// Transient sets written in this list, found by a hash of their layout and bindings: the same bindings again bind the
	// earlier one rather than write another
	readonly Dictionary<int, int> writtenByContent = new();
	readonly List<WrittenSet> written = new();

	/// <summary>Transient sets written since the list began, for tests.</summary>
	internal int TransientSetsWritten { get; private set; }

	/// <summary>The view set the draws that follow bind (<see cref="SetViewSet"/>); the device's default until one is set.</summary>
	internal ulong BoundViewSet => viewSet == device.DefaultViewSet ? 0 : viewSet.Index | ((ulong)viewSet.Generation << 32);

	readonly record struct WrittenSet( nint Buffer, long Offset, BindingLayoutHandle Layout, Binding[] Bindings );

	void ResetBindings()
	{
		lastBindPoint = -1;
		dirty[0] = dirty[1] = 0;
		Array.Clear( setBuffer );
		Array.Clear( setPosition );
		Array.Clear( dynamicCounts );
		viewSet = device.DefaultViewSet;
		written.Clear();
		writtenByContent.Clear();
		TransientSetsWritten = 0;
	}

	void RecycleBindings()
	{
		// The upload pages these sets lived in are reused once the list is recycled
		written.Clear();
		writtenByContent.Clear();
	}

	void ForgetBindingState()
	{
		dirty[0] = dirty[1] = DirtyAll;
	}

	/// <summary>
	/// Bind a transient set (<see cref="Device.CreateBindingSet"/>'s layout, written here from <paramref name="bindings"/>) for the
	/// draws and dispatches that follow. Identical bindings in this list reuse the set written earlier.
	/// </summary>
	public void SetBindings( int set, BindingLayoutHandle layout, ReadOnlySpan<Binding> bindings )
	{
		if ( (uint)set >= ShaderAbi.BindlessSet ) throw new ArgumentOutOfRangeException( nameof( set ), "Transient sets are 0 to 3" );
		Recording();

		var record = device.Get( layout );
		var hash = device.ReusesTransientSets ? ContentHash( layout, bindings ) : 0;
		if ( device.ReusesTransientSets && writtenByContent.TryGetValue( hash, out var at ) )
		{
			var earlier = written[at];
			if ( earlier.Layout == layout && Same( earlier.Bindings, bindings ) )
			{
				Bind( set, earlier.Buffer, earlier.Offset, default );
				return;
			}
		}

		var allocation = AllocateUpload( record.IdCount * 8, 16 );
		var data = allocation.Data;
		data.Clear();
		fixed ( byte* words = data )
		{
			device.WriteDescriptors( (ulong*)words, record, bindings );
		}

		var buffer = device.Get( allocation.Buffer ).Buffer;
		TransientSetsWritten++;
		if ( device.ReusesTransientSets )
		{
			writtenByContent[hash] = written.Count;
			written.Add( new WrittenSet( buffer, allocation.Offset, layout, bindings.ToArray() ) );
		}

		Bind( set, buffer, allocation.Offset, default );
	}

	/// <summary>
	/// Bind a persistent set (<see cref="Device.CreateBindingSet"/>) for the draws and dispatches that follow, with the offsets
	/// of its <see cref="BindingType.UniformBufferDynamic"/> bindings in binding order.
	/// </summary>
	public void SetBindingSet( int set, BindingSetHandle bindingSet, ReadOnlySpan<uint> dynamicOffsets = default )
	{
		if ( (uint)set >= ShaderAbi.BindlessSet ) throw new ArgumentOutOfRangeException( nameof( set ), "Pipeline sets are 0 to 3" );
		if ( dynamicOffsets.Length > MaxDynamicOffsets ) throw new ArgumentException( $"At most {MaxDynamicOffsets} dynamic offsets a set" );
		Recording();

		var slice = device.Get( bindingSet ).Slice;
		Bind( set, slice.Buffer, slice.Offset, dynamicOffsets );
	}

	/// <summary>Bind the view set (<see cref="Device.ViewSetLayout"/>) the draws and dispatches that follow read.</summary>
	public void SetViewSet( BindingSetHandle bindingSet )
	{
		Recording();
		if ( device.Get( bindingSet ).Layout != device.ViewSetLayout ) throw new ArgumentException( "A view set is laid out as Device.ViewSetLayout" );
		if ( viewSet == bindingSet ) return;

		viewSet = bindingSet;
		dirty[0] |= 1 << ShaderAbi.ViewSet;
		dirty[1] |= 1 << ShaderAbi.ViewSet;
	}

	/// <summary>Write push constants at <paramref name="offset"/> bytes, for the pipeline that's bound.</summary>
	public void PushConstants<T>( in T data, int offset = 0 ) where T : unmanaged
	{
		Recording();
		if ( lastBindPoint < 0 ) throw new InvalidOperationException( "Bind a pipeline before setting push constants" );
		if ( (uint)offset > ShaderAbi.PushConstantSize - sizeof( T ) || ((offset | sizeof( T )) & 3) != 0 )
			throw new ArgumentException( $"Push constants are {ShaderAbi.PushConstantSize} bytes and must be written in four-byte words" );

		fixed ( T* source = &data )
		{
			new ReadOnlySpan<byte>( source, sizeof( T ) ).CopyTo( pushConstants.AsSpan( offset ) );
		}

		dirty[0] |= DirtyPush;
		dirty[1] |= DirtyPush;
	}

	/// <summary>Set the bind point's argument buffers, dynamic offsets and push constants that changed since the encoder began.</summary>
	internal void ApplyBindings( int bindPoint )
	{
		var mask = dirty[bindPoint];
		if ( mask == 0 ) return;

		dirty[bindPoint] = 0;
		var graphics = bindPoint == Device.BindPointGraphics;
		for ( var set = 0; set < 4; set++ )
		{
			if ( (mask & 1 << set) != 0 && setBuffer[set] != 0 )
			{
				BindArgument( graphics, set, setBuffer[set], setPosition[set] );
				setBinds++;
			}
		}

		if ( (mask & 1 << ShaderAbi.BindlessSet) != 0 )
		{
			BindArgument( graphics, ShaderAbi.BindlessSet, device.Bindless.Buffer, 0 );
			setBinds++;
		}

		if ( (mask & 1 << ShaderAbi.ViewSet) != 0 )
		{
			var slice = device.Get( viewSet ).Slice;
			BindArgument( graphics, ShaderAbi.ViewSet, slice.Buffer, slice.Offset );
			setBinds++;
		}

		if ( (mask & DirtyDynamic) != 0 ) ApplyDynamicOffsets( graphics );
		if ( (mask & DirtyPush) != 0 ) fixed ( byte* push = pushConstants ) BindBytes( graphics, MetalAbi.PushConstantsIndex, (nint)push, pushConstants.Length );
	}

	// Bind caller sets, packed in set order: the pipeline's dynamic slots are numbered the same way
	void ApplyDynamicOffsets( bool graphics )
	{
		Span<uint> packed = stackalloc uint[4 * MaxDynamicOffsets];
		var count = 0;
		for ( var set = 0; set < 4; set++ )
		{
			dynamicOffsets.AsSpan( set * MaxDynamicOffsets, dynamicCounts[set] ).CopyTo( packed[count..] );
			count += dynamicCounts[set];
		}

		if ( count == 0 ) return;
		fixed ( uint* offsets = packed ) BindBytes( graphics, MetalAbi.DynamicOffsetsIndex, (nint)offsets, count * sizeof( uint ) );
	}

	void Bind( int set, nint buffer, long position, ReadOnlySpan<uint> offsets )
	{
		var changed = setBuffer[set] != buffer || setPosition[set] != position || dynamicCounts[set] != offsets.Length
			|| !offsets.SequenceEqual( dynamicOffsets.AsSpan( set * MaxDynamicOffsets, offsets.Length ) );
		if ( !changed ) return;

		setBuffer[set] = buffer;
		setPosition[set] = position;
		dynamicCounts[set] = offsets.Length;
		offsets.CopyTo( dynamicOffsets.AsSpan( set * MaxDynamicOffsets ) );

		dirty[0] |= 1 << set | DirtyDynamic;
		dirty[1] |= 1 << set | DirtyDynamic;
	}

	void BindArgument( bool graphics, int index, nint buffer, long position )
	{
		if ( graphics )
		{
			ObjC.Send( encoder, Sel.setVertexBuffer_offset_atIndex_, buffer, (nint)position, index );
			ObjC.Send( encoder, Sel.setFragmentBuffer_offset_atIndex_, buffer, (nint)position, index );
		}
		else
		{
			ObjC.Send( encoder, Sel.setBuffer_offset_atIndex_, buffer, (nint)position, index );
		}
	}

	void BindBytes( bool graphics, int index, nint bytes, int length )
	{
		if ( graphics )
		{
			ObjC.Send( encoder, Sel.setVertexBytes_length_atIndex_, bytes, length, index );
			ObjC.Send( encoder, Sel.setFragmentBytes_length_atIndex_, bytes, length, index );
		}
		else
		{
			ObjC.Send( encoder, Sel.setBytes_length_atIndex_, bytes, length, index );
		}
	}

	static int ContentHash( BindingLayoutHandle layout, ReadOnlySpan<Binding> bindings )
	{
		var hash = ((ulong)layout.Index << 32 | layout.Generation) * 0x9E3779B97F4A7C15UL;
		foreach ( ref readonly var b in bindings )
		{
			hash = Mix( hash, (ulong)(uint)b.Slot | (ulong)(uint)b.ArrayElement << 16 | (ulong)b.Type << 32 | (ulong)b.Layout << 40 | (b.Srgb ? 1UL << 48 : 0) );
			hash = Mix( hash, (ulong)b.Buffer.Index | (ulong)b.Buffer.Generation << 32 );
			hash = Mix( hash, (ulong)b.Offset ^ (ulong)b.Size << 40 );
			hash = Mix( hash, (ulong)b.Texture.Index | (ulong)b.Texture.Generation << 32 );
			hash = Mix( hash, (ulong)b.View.Index | (ulong)b.View.Generation << 32 );
			hash = Mix( hash, (ulong)b.Sampler.Index | (ulong)b.Sampler.Generation << 32 );
		}

		return (int)(hash ^ hash >> 32);

		static ulong Mix( ulong hash, ulong value ) => (hash ^ value) * 0x100000001B3UL + (hash >> 29);
	}

	static bool Same( ReadOnlySpan<Binding> a, ReadOnlySpan<Binding> b )
	{
		if ( a.Length != b.Length ) return false;
		for ( var i = 0; i < a.Length; i++ )
		{
			if ( !a[i].Same( b[i] ) ) return false;
		}

		return true;
	}
}
