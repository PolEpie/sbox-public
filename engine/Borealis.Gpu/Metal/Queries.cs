using Borealis.Gpu.Metal;

namespace Borealis.Gpu;

/// <summary>
/// Occlusion queries: how many samples the draws between <see cref="CommandList.BeginQuery(OcclusionQueries, int)"/> and its
/// end passed. Metal counts into a shared buffer of 8-byte results (the pass's <c>visibilityResultBuffer</c>).
/// </summary>
public sealed unsafe class OcclusionQueries : IDisposable
{
	readonly Device device;
	nint buffer;
	nint mapped;

	// The list that last wrote each query and which of its recordings, so a read waits for that list to finish
	readonly CommandList[] writers;
	readonly int[] recordings;

	/// <summary>How many queries it has.</summary>
	public int Count { get; }

	/// <summary>The <c>MTLBuffer</c> the results are counted into: <see cref="Count"/> 8-byte results.</summary>
	internal nint Buffer => buffer;

	internal OcclusionQueries( Device device, int count )
	{
		ArgumentOutOfRangeException.ThrowIfLessThan( count, 1 );
		this.device = device;
		Count = count;
		writers = new CommandList[count];
		recordings = new int[count];
		(buffer, mapped) = device.MakeSharedBuffer( count * 8L, "Occlusion queries" );
	}

	/// <summary>Remember that <paramref name="list"/> wrote query <paramref name="index"/>: it can't be read until the list has finished.</summary>
	internal void Note( int index, CommandList list )
	{
		lock ( writers )
		{
			writers[index] = list;
			recordings[index] = list.RecordingId;
		}
	}

	/// <summary>The samples query <paramref name="index"/> counted, once the work that wrote it has finished; false before.</summary>
	public bool TryRead( int index, out ulong samples )
	{
		if ( index < 0 || index >= Count ) throw new ArgumentOutOfRangeException( nameof( index ) );
		CommandList list;
		int recording;
		lock ( writers )
		{
			list = writers[index];
			recording = recordings[index];
		}

		// A list recorded again since is long done; one still recording, or submitted and not finished, isn't
		if ( list is not null && list.RecordingId == recording && (list.IsRecording || !list.Submitted.IsValid || !device.IsComplete( list.Submitted )) )
		{
			samples = 0;
			return false;
		}

		samples = buffer == 0 ? 0 : *(ulong*)(mapped + index * 8);
		return true;
	}

	/// <summary>Release the query buffer once the GPU is done with it.</summary>
	public void Dispose()
	{
		if ( buffer == 0 ) return;
		var released = buffer;
		buffer = 0;
		device.Defer( () => device.FreeSharedBuffer( released ) );
	}
}

/// <summary>
/// GPU timestamps: not available on Metal (<see cref="DeviceCapabilities.Timestamps"/> is false), so nothing is written and
/// <see cref="TryRead"/> is false. Metal System Trace in Xcode times passes by their labels.
/// </summary>
public sealed class TimestampQueries : IDisposable
{
	readonly Device device;

	/// <summary>How many timestamps it has.</summary>
	public int Count { get; }

	internal TimestampQueries( Device device, int count )
	{
		this.device = device;
		Count = count;
	}

	/// <summary>Always false: no timestamp is written.</summary>
	public bool TryRead( int first, Span<ulong> ticks )
	{
		if ( first < 0 || first + ticks.Length > Count ) throw new ArgumentOutOfRangeException( nameof( first ) );
		return false;
	}

	/// <summary>Reset timestamps on the CPU: nothing to reset.</summary>
	public void ResetOnHost( int first, int count )
	{
		if ( first < 0 || count < 0 || first + count > Count ) throw new ArgumentOutOfRangeException( nameof( first ) );
		if ( !device.Capabilities.HostQueryReset ) throw new InvalidOperationException( "The device can't reset queries on the CPU" );
	}

	/// <summary>Nothing to free.</summary>
	public void Dispose() { }
}

/// <summary>What the pipeline statistics query counts, for the work between its begin and end.</summary>
public readonly record struct PipelineCounts( ulong Primitives, ulong VertexInvocations, ulong ClippedPrimitives, ulong FragmentInvocations, ulong ComputeInvocations );

/// <summary>
/// Pipeline statistics queries: not available on Metal (<see cref="DeviceCapabilities.PipelineStatistics"/> is false), so they
/// can't be made.
/// </summary>
public sealed class PipelineStatistics : IDisposable
{
	/// <summary>How many queries it has.</summary>
	public int Count { get; }

	internal PipelineStatistics( Device device, int count )
	{
		if ( !device.Capabilities.PipelineStatistics ) throw new GpuException( $"{device.Adapter.Name} has no pipeline statistics queries" );
		Count = count;
	}

	/// <summary>Always false.</summary>
	public bool TryRead( int first, Span<PipelineCounts> counts ) => false;

	/// <summary>Nothing to reset.</summary>
	public void ResetOnHost( int first, int count ) { }

	/// <summary>Nothing to free.</summary>
	public void Dispose() { }
}

public sealed partial class Device
{
	/// <summary>Make occlusion queries.</summary>
	public OcclusionQueries CreateOcclusionQueries( int count ) => KeepQueries( new OcclusionQueries( this, count ) );

	/// <summary>Make timestamp queries.</summary>
	public TimestampQueries CreateTimestamps( int count ) => KeepQueries( new TimestampQueries( this, count ) );

	/// <summary>Make pipeline statistics queries.</summary>
	public PipelineStatistics CreatePipelineStatistics( int count ) => KeepQueries( new PipelineStatistics( this, count ) );

	// Query objects still alive, disposed with the device if their owners haven't: an owner disposed after the device finds its
	// buffer gone rather than freeing it on a destroyed device
	readonly List<WeakReference<IDisposable>> queryPools = new();

	T KeepQueries<T>( T pool ) where T : class, IDisposable
	{
		lock ( queryPools )
		{
			queryPools.RemoveAll( p => !p.TryGetTarget( out _ ) );
			queryPools.Add( new WeakReference<IDisposable>( pool ) );
		}

		return pool;
	}

	void DestroyQueryPools()
	{
		lock ( queryPools )
		{
			foreach ( var pool in queryPools ) if ( pool.TryGetTarget( out var alive ) ) alive.Dispose();
			queryPools.Clear();
		}
	}
}
