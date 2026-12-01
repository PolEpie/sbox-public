using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu;

// Members of the Vulkan device the Metal one has too, as much as the code above Borealis.Gpu uses them: what has no Metal
// counterpart (native handles, hardware counters, relocation, pipeline libraries) is there with its behaviour when absent.

/// <summary>
/// Begins and ends profiler zones (Tracy in the engine): a zone's name is a UTF-8 string that lives for the process, its colour
/// 0xRRGGBBAA. What <see cref="Device.Profiler"/> takes.
/// </summary>
public interface IDeviceProfiler
{
	/// <summary>Begin a zone on the calling thread.</summary>
	void BeginZone( nint name, uint color );

	/// <summary>End the calling thread's innermost zone.</summary>
	void EndZone();
}

/// <summary>The device's Vulkan handles: none here, see <see cref="Device.Native"/>.</summary>
public readonly record struct NativeDevice( nint Instance, nint PhysicalDevice, nint Device, nint GetInstanceProcAddr, uint GraphicsFamily );

/// <summary>A texture's Vulkan handles: none here, see <see cref="Device.NativeOf"/>.</summary>
public readonly record struct NativeTexture( ulong Image, ulong View, int Format, int Width, int Height );

/// <summary>Statistics the driver reports for a pipeline's shaders: none on Metal.</summary>
public sealed record ShaderStatistics( string Pipeline, string Executable, uint Stages, int WaveSize, IReadOnlyDictionary<string, double> Values );

public sealed unsafe partial class Device
{
	//
	// Losing the device
	//

	int lost;

	/// <summary>Whether the device was lost: a command buffer finished with an error, or the GPU stopped answering.</summary>
	public bool IsLost => Volatile.Read( ref lost ) != 0;

	/// <summary>What the device said when it was lost, with the last submissions.</summary>
	public string LostReport { get; private set; }

	/// <summary>Seconds the GPU may take to finish what a wait is for before the device is taken as lost.</summary>
	public double HangSeconds { get; set; } = 20;

	bool driverLost;

	/// <summary>Whether the device was lost to a host timeout, not an error the driver reported: what was submitted may still be running.</summary>
	internal bool IsHung => IsLost && !driverLost;

	//
	// GPU time: what the queue spent running command buffers, from Metal's commit feedback
	//

	readonly object gpuBusyLock = new();
	double gpuBusySeconds, gpuBusyEnd;

	/// <summary>
	/// Seconds the GPU has spent running work since the device was made: the time between each finished command buffer's start
	/// and end, overlaps counted once. Take the difference over a run of frames to see whether the GPU or the CPU limits them.
	/// </summary>
	public double GpuBusySeconds
	{
		get { lock ( gpuBusyLock ) return gpuBusySeconds; }
	}

	internal void NoteGpuInterval( double start, double end )
	{
		if ( end <= start ) return;
		lock ( gpuBusyLock )
		{
			if ( end <= gpuBusyEnd ) return;
			gpuBusySeconds += end - Math.Max( start, gpuBusyEnd );
			gpuBusyEnd = end;
		}
	}

	const double SlowWaitSeconds = 5;

	internal void MarkLost( string reason, bool byDriver = false )
	{
		if ( Interlocked.Exchange( ref lost, 1 ) != 0 ) return;
		driverLost = byDriver;

		string report;
		try { report = DescribeRecentSubmissions(); }
		catch ( Exception e ) { report = $"(couldn't describe the recent submissions: {e.Message})"; }

		LostReport = $"{reason}\n{report}";
		message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Gpu.DeviceLost", $"Device lost: {reason}" ) );
	}

	internal void ThrowIfLost( string call )
	{
		if ( IsLost ) throw new GpuException( $"{call}: the Metal device was lost" );
	}

	/// <summary>Wait for the queue's timeline to reach <paramref name="value"/>; the device is taken as lost when the GPU doesn't in <see cref="HangSeconds"/>.</summary>
	internal void WaitForTimeline( DeviceQueue queue, ulong value )
	{
		var start = Stopwatch.GetTimestamp();
		var said = false;
		while ( !IsLost )
		{
			if ( queue.WaitShared( value, 500 ) ) return;
			var waited = Stopwatch.GetElapsedTime( start ).TotalSeconds;
			if ( waited >= HangSeconds )
			{
				MarkLost( $"The GPU didn't reach {value} in {waited:F0} s (completed {queue.CompletedSeen})" );
				return;
			}

			if ( !said && waited >= SlowWaitSeconds )
			{
				said = true;
				message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Gpu.SlowWait", $"Waited {waited:F0} s for {value} (completed {queue.CompletedSeen})" ) );
			}
		}
	}

	//
	// The gate: recording lists, persistent set writes, bindless additions, views and destruction hold it, so a move
	// (sampler settings, texture replacement) never happens under them. Users count up; a move sets 'moving' and goes ahead
	// only when no one is in.
	//

	int gateUsers, gateMoving, moverThread;
	readonly object gateOpened = new();

	/// <summary>
	/// Enter the gate: false (and nothing to exit) on the thread doing a move, which uses the device itself. Waits while a move
	/// is going on.
	/// </summary>
	internal bool EnterGate()
	{
		if ( Volatile.Read( ref moverThread ) == Environment.CurrentManagedThreadId ) return false;
		while ( true )
		{
			Interlocked.Increment( ref gateUsers );
			if ( Volatile.Read( ref gateMoving ) == 0 ) return true;
			Interlocked.Decrement( ref gateUsers );

			var spin = new SpinWait();
			while ( Volatile.Read( ref gateMoving ) != 0 && !spin.NextSpinWillYield ) spin.SpinOnce();
			if ( Volatile.Read( ref gateMoving ) == 0 ) continue;

			lock ( gateOpened )
			{
				while ( Volatile.Read( ref gateMoving ) != 0 ) Monitor.Wait( gateOpened, 50 );
			}
		}
	}

	internal void ExitGate() => Interlocked.Decrement( ref gateUsers );

	/// <summary>Lists and writes in the gate now, for the tests.</summary>
	internal int GateUsers => Volatile.Read( ref gateUsers );

	/// <summary>Close the gate for a move if no one is in it.</summary>
	internal bool TryBeginMove()
	{
		if ( Interlocked.CompareExchange( ref gateMoving, 1, 0 ) != 0 ) return false;
		if ( Volatile.Read( ref gateUsers ) != 0 )
		{
			OpenGate();
			return false;
		}

		Volatile.Write( ref moverThread, Environment.CurrentManagedThreadId );
		return true;
	}

	internal void EndMove()
	{
		Volatile.Write( ref moverThread, 0 );
		OpenGate();
	}

	void OpenGate()
	{
		lock ( gateOpened )
		{
			Volatile.Write( ref gateMoving, 0 );
			Monitor.PulseAll( gateOpened );
		}
	}

	/// <summary>
	/// Throw for a dispatch of a negative count, which Metal would read as billions of groups. Metal has no 65535 limit on the
	/// groups of a dispatch as Vulkan devices may (a 1D grid of millions of groups is ordinary), so a count of any size goes
	/// through: a bake that dispatches one group per 64 luxels needs 65536 of them from 4.2 million luxels.
	/// </summary>
	internal void CheckGroupCounts( int x, int y, int z )
	{
		if ( x < 0 || y < 0 || z < 0 )
			throw new ArgumentOutOfRangeException( nameof( x ), $"A dispatch of {x} x {y} x {z} groups has a negative count" );
	}

	//
	// Relocation: Metal places and moves memory itself
	//

	/// <summary>Hold moves: there are none, so this is only remembered.</summary>
	public bool HoldRelocation { get; set; }

	/// <summary>Device buffers moved so far: 0.</summary>
	public long RelocatedBuffers => 0;

	/// <summary>Bytes of buffers moved so far: 0.</summary>
	public long RelocatedBufferBytes => 0;

	/// <summary>Textures moved so far: 0.</summary>
	public long RelocatedTextures => 0;

	/// <summary>Bytes of textures moved so far: 0.</summary>
	public long RelocatedTextureBytes => 0;

	/// <summary>Moves done: 0.</summary>
	public long Relocations => 0;

	/// <summary>Moves put off: 0.</summary>
	public long RelocationsPutOff => 0;

	/// <summary>Blocks left undrained: 0.</summary>
	public long RelocationsRefused => 0;

	/// <summary>Moves without room: 0.</summary>
	public long RelocationsWithoutRoom => 0;

	/// <summary>Moves put off for a block being made: 0.</summary>
	public long RelocationsAwaitingBlock => 0;

	/// <summary>Seconds between moves (nothing moves here).</summary>
	public static double RelocationSpacing { get; set; } = 0.25;

	// Bindings rewritten for moved or replaced textures, the views made again, what they replaced
	internal int RelocatedBindings { get; private set; }

	readonly HashSet<TextureHandle> movedTextures = new();
	readonly HashSet<TextureViewHandle> movedViews = new();
	readonly List<nint> oldViews = new();

	// Textures about to take another handle's image (a replacement's new image), and the views of them made over that image
	// before anything is swapped
	readonly Dictionary<TextureHandle, TextureHandle> takingImageOf = new();
	readonly List<(uint Index, uint Generation, nint View)> viewsAhead = new();

	/// <summary>Called before each view is made ahead (<see cref="MakeViewsAhead"/>) with how many are made so far, for the tests to make one fail.</summary>
	internal Action<int> MakingViewForTests { get; set; }

	/// <summary>
	/// Make every view of a texture in <see cref="takingImageOf"/> over the image it's taking, before anything is swapped:
	/// one that can't be made destroys those made and throws, with nothing changed.
	/// </summary>
	void MakeViewsAhead()
	{
		if ( takingImageOf.Count == 0 ) return;
		try
		{
			var limit = Views.Limit;
			for ( uint index = 1; index < limit; index++ )
			{
				ref var view = ref Views.At( index, out var generation );
				if ( view.View == 0 || !takingImageOf.TryGetValue( view.Texture, out var source ) ) continue;
				MakingViewForTests?.Invoke( viewsAhead.Count );
				viewsAhead.Add( (index, generation, MakeViewOf( Get( source ), view.Info, out _ )) );
			}
		}
		catch
		{
			DestroyViewsAhead();
			throw;
		}
	}

	/// <summary>Destroy the views made ahead that didn't go in: nothing ever named them.</summary>
	void DestroyViewsAhead()
	{
		foreach ( var (_, _, made) in viewsAhead ) DestroyViewLater( made );
		viewsAhead.Clear();
	}

	/// <summary>
	/// Once the textures have swapped: each view made ahead takes its view's place, keeping its handle and bindless slots;
	/// the view it replaces goes once the frame is done.
	/// </summary>
	void PutViewsIn()
	{
		foreach ( var (index, generation, made) in viewsAhead )
		{
			ref var view = ref Views.At( index, out var now );
			if ( now != generation || view.View == 0 || !movedTextures.Contains( view.Texture ) )
			{
				// Its texture didn't swap (destroyed meanwhile): nothing names the view made for it
				DestroyViewLater( made );
				continue;
			}

			oldViews.Add( view.View );
			view.View = made;
			if ( view.BindlessIndex >= 0 ) Bindless.SetTexture( view.BindlessIndex, view.View, view.View );
			if ( view.StorageIndex >= 0 ) Bindless.SetStorage( view.StorageIndex, view.View );
			movedViews.Add( new TextureViewHandle( index, generation ) );
		}

		viewsAhead.Clear();
	}

	// The thread frames begin on, for the breadcrumbs of a loss report
	int frameThread;

	/// <summary>The device-local bytes of an allocation: a buffer or texture in private memory (not a mapped one).</summary>
	internal static long VideoBytes( in Borealis.Gpu.Memory.Allocation memory ) => memory.Mapped == 0 ? (long)memory.Size : 0;

	/// <summary>Whether a blit can write <paramref name="format"/>: Metal blits by drawing, so any colour target format.</summary>
	public bool SupportsBlitInto( Format format ) => Supports( format, TextureUsage.ColorTarget );

	/// <summary>A buffer's raw bindless slot, one a shader can name in 10 bits: every slot here is (1024 of them).</summary>
	public int EncodableBindlessIndex( BufferHandle buffer ) => BindlessIndex( buffer );

	/// <summary>
	/// A graphics pipeline made on the builder threads for a draw that may want it later: draws with it are skipped until
	/// <see cref="IsReady"/>. Metal's builders take what they're given in order, so <paramref name="order"/> is only a hint.
	/// </summary>
	public PipelineHandle CreateGraphicsPipelineAhead( in GraphicsPipelineInfo info, int order = 0 )
	{
		CheckSets( info.Sets );
		return Defer( info );
	}

	long peakDeviceLocal;

	/// <summary>The most device memory in use so far, as seen at frame starts and when asked.</summary>
	public long PeakDeviceLocalUsed
	{
		get
		{
			NotePeakDeviceLocal();
			return Volatile.Read( ref peakDeviceLocal );
		}
	}

	/// <summary>Start <see cref="PeakDeviceLocalUsed"/> again from the use now.</summary>
	public void ResetPeakDeviceLocal() => Volatile.Write( ref peakDeviceLocal, Volatile.Read( ref allocatedBytes ) );

	void NotePeakDeviceLocal()
	{
		var now = Volatile.Read( ref allocatedBytes );
		long seen;
		while ( (seen = Volatile.Read( ref peakDeviceLocal )) < now && Interlocked.CompareExchange( ref peakDeviceLocal, now, seen ) != seen ) { }
	}

	/// <summary>Empty memory blocks being drained into others: Metal places memory itself, so there are none.</summary>
	void RelocateDraining() { }

	/// <summary>A copy of a texture in other memory: Metal moves memory itself, so there's none.</summary>
	public TextureHandle Relocate( TextureHandle texture, ImageLayout layout = ImageLayout.ShaderRead ) => default;

	/// <summary>Whether a texture sits in a mostly empty block of memory: no blocks here.</summary>
	public bool InSparseBlock( TextureHandle texture, double fullness ) => false;

	/// <summary>Whether a texture's memory is being emptied: no blocks here.</summary>
	public bool InDrainingBlock( TextureHandle texture ) => false;

	/// <summary>Whether blocks are being emptied: no blocks here.</summary>
	public bool Defragmenting => false;

	/// <summary>Bytes a texture's memory takes.</summary>
	public long MemorySizeOf( TextureHandle texture ) => (long)Get( texture ).Memory.Size;

	static ulong OwnerOf( TextureHandle texture ) => texture.Index | ((ulong)texture.Generation << 32);

	/// <summary>The layout the device last saw a texture's mip and layer left in by submitted work, for the tests.</summary>
	internal ImageLayout LayoutOf( TextureHandle texture, int mip = 0, int layer = 0 )
	{
		ref var record = ref Get( texture );
		return record.Layouts.Unknown ? (ImageLayout)(-1) : record.Layouts.Of( mip, layer, record.ArrayLayers );
	}

	readonly object layoutLock = new();

	/// <summary>
	/// A submitted list's texture barriers, in the order recorded: the layouts its textures are left in once it has run.
	/// Under its queue's submit lock, so a queue's lists apply in the order they run.
	/// </summary>
	void ApplyLayouts( CommandList list )
	{
		var changes = list.LayoutChanges;
		if ( changes.IsEmpty ) return;
		lock ( layoutLock )
		{
			foreach ( ref readonly var change in changes )
			{
				if ( !Textures.IsAlive( change.Texture.Index, change.Texture.Generation ) ) continue;
				ref var record = ref Get( change.Texture );
				if ( checkBarrierLayouts ) CheckOldLayout( list, change, record );
				record.Layouts.Apply( change.BaseMip, change.MipCount, change.BaseLayer, change.LayerCount, change.NewLayout, record.Info.Mips, record.ArrayLayers );
			}
		}
	}

	// DeviceOptions.Validation: CheckOldLayout is the device's own
	bool checkBarrierLayouts;

	/// <summary>
	/// With validation: a submitted barrier moves its subresources from where the lists submitted before left them. Its old
	/// layout was taken when it was recorded; a list recorded beside another that moved the texture, and submitted after it,
	/// would move it from the wrong one.
	/// </summary>
	void CheckOldLayout( CommandList list, in TextureBarrier change, in TextureRecord record )
	{
		if ( change.OldLayout == ImageLayout.Undefined || record.Layouts.Unknown ) return;
		var mips = Math.Max( record.Info.Mips, 1 );
		var layers = Math.Max( record.ArrayLayers, 1 );
		var mipEnd = change.MipCount > 0 ? Math.Min( change.BaseMip + change.MipCount, mips ) : mips;
		var layerEnd = change.LayerCount > 0 ? Math.Min( change.BaseLayer + change.LayerCount, layers ) : layers;
		for ( int mip = change.BaseMip; mip < mipEnd; mip++ )
		{
			for ( int layer = change.BaseLayer; layer < layerEnd; layer++ )
			{
				var tracked = record.Layouts.Of( mip, layer, layers );
				if ( tracked == change.OldLayout ) continue;
				message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Gpu.BarrierOldLayout", $"'{list.Name}' moves '{record.Info.Name}' mip {mip} layer {layer} from {change.OldLayout}, but the lists submitted before left it in {tracked}" ) );
				return;
			}
		}
	}

	//
	// What Vulkan hands out and Metal doesn't
	//

	/// <summary>The device's Vulkan handles: there are none.</summary>
	public NativeDevice Native => default;

	/// <summary>The Vulkan loader's entry point: there's no loader.</summary>
	public static nint LoaderProcAddr => 0;

	/// <summary>A texture's Vulkan handles: there are none.</summary>
	public NativeTexture NativeOf( TextureHandle texture ) => throw new NotSupportedException( "The Metal device has no Vulkan handles" );

	/// <summary>Hardware performance counters: not available on Metal.</summary>
	public GpuCounters Counters => null;

	/// <summary>Statistics the driver reports for pipelines' shaders: none.</summary>
	public IReadOnlyCollection<ShaderStatistics> ShaderStatistics => [];

	/// <summary>Profiler zones around slow calls, on whichever thread makes them; null for none.</summary>
	public IDeviceProfiler Profiler { get; set; }

	static readonly nint ZonePipeline = Marshal.StringToCoTaskMemUTF8( "Borealis.Gpu Create Pipeline" );
	static readonly nint ZoneShaderModule = Marshal.StringToCoTaskMemUTF8( "Borealis.Gpu Create Shader Module" );

	/// <summary>The name of the zone around a pipeline's creation, for a profiler that times them.</summary>
	public static nint PipelineZoneName => ZonePipeline;

	/// <summary>The name of the zone around a shader module's creation, for a profiler that times them.</summary>
	public static nint ShaderModuleZoneName => ZoneShaderModule;

	ZoneScope Zone( nint name )
	{
		var profiler = Profiler;
		profiler?.BeginZone( name, 0xFF8040FF );
		return new ZoneScope( profiler );
	}

	internal readonly struct ZoneScope( IDeviceProfiler profiler ) : IDisposable
	{
		public void Dispose() => profiler?.EndZone();
	}

	/// <summary>Whether fast pipeline links are replaced by optimised ones: there are no links, so this is only remembered.</summary>
	internal bool OptimisesLinks { get; set; } = true;

	/// <summary>Frames that took the device longer than its watch allows: there's no watch, so 0.</summary>
	public int FrameStalls => 0;

	/// <summary>What the device is doing, for its watch: nothing is watching.</summary>
	internal Doing Enter( string what ) => default;

	internal readonly struct Doing : IDisposable
	{
		public void Dispose() { }
	}
}
