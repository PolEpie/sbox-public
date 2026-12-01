using Borealis.Gpu.Memory;
using Borealis.Gpu.Metal;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// The graphics device: Metal under the same contract as the Vulkan one (this is the <c>-p:GpuBackend=Metal</c> build of
/// Borealis.Gpu). It makes the buffers, textures, samplers, shaders and pipelines, records and submits command lists, and
/// presents swap chains. Shaders arrive as SPIR-V and are translated to Metal Shading Language with SPIRV-Cross when a
/// pipeline is made; descriptor sets are argument buffers written directly (<see cref="MetalAbi"/>).
/// </summary>
public sealed unsafe partial class Device : IDisposable
{
	/// <summary>The <c>MTLDevice</c>.</summary>
	internal readonly nint Mtl;

	/// <summary>The one <c>MTL4CommandQueue</c>, for every <see cref="QueueType"/>.</summary>
	internal readonly nint CommandQueue;

	/// <summary>The <c>MTLSharedEvent</c> whose value is the queue's timeline (<see cref="SyncPoint.Value"/>).</summary>
	internal readonly nint Timeline;

	/// <summary>The block every commit's options hold as their feedback handler: it reports a command buffer that ended in error.</summary>
	internal readonly nint FeedbackBlock;

	readonly long feedbackId;

	readonly Action<DeviceMessage> message;
	// MTLMathMode the shaders compile with
	readonly nint mathMode;
	readonly Metal.MslTranslator translator;
	volatile bool disposed;

	/// <summary>The GPU the device runs on.</summary>
	public AdapterInfo Adapter { get; }

	/// <summary>What the device supports.</summary>
	public DeviceCapabilities Capabilities { get; }

	/// <summary>How many frames the CPU may record ahead of the GPU.</summary>
	public int FramesInFlight { get; }

	/// <summary>Validation errors reported so far: always 0, Metal's validation layer reports to the process's stderr.</summary>
	public int ValidationErrors => 0;

	/// <summary>Whether a validation layer is on: never.</summary>
	public bool ValidationEnabled => false;

	/// <summary>
	/// Whether <see cref="CommandList.SetBindings"/> reuses a transient set written earlier in the list when the bindings
	/// are identical.
	/// </summary>
	public bool ReusesTransientSets { get; set; } = true;

	static readonly Lazy<bool> supported = new( ProbeSupport );

	static bool ProbeSupport()
	{
		if ( !OperatingSystem.IsMacOS() || !ObjC.Available || !SpirvCross.IsAvailable ) return false;
		var device = ObjC.CreateSystemDefaultDevice();
		if ( device == 0 ) return false;
		ObjC.Release( device );
		return true;
	}

	/// <summary>Whether a Metal device can be made here: a Metal GPU, and SPIRV-Cross to translate shaders with.</summary>
	public static bool IsSupported => supported.Value;

	/// <summary>Make a device.</summary>
	public static Device Create( DeviceOptions options = null ) => new( options ?? new DeviceOptions() );

	Device( DeviceOptions options )
	{
		if ( !OperatingSystem.IsMacOS() || !ObjC.Available ) throw new GpuException( "Metal isn't available on this platform" );
		using var pool = new AutoreleasePool();

		var version = ObjC.SendVersion( ObjC.Send( ObjC.Class( "NSProcessInfo" ), Sel.processInfo ), Sel.operatingSystemVersion );
		if ( version.Major < 26 ) throw new GpuException( "Metal 4 needs macOS 26 or later" );
		if ( !SpirvCross.IsAvailable ) throw new GpuException( "SPIRV-Cross (libspirv-cross-c-shared.dylib) wasn't found; the Metal device needs it to translate shaders" );

		message = options.Message;
		crashReporter = options.CrashReporter;
		FramesInFlight = Math.Clamp( options.FramesInFlight, 1, 4 );
		checkBarrierLayouts = options.Validation;
		// Relaxed: the fast optimisations, but infinities and NaNs kept, which shaders test for (isnan) to clean their history
		// buffers. 20% more frames than safe in nrp; BOREALIS_METAL_MATH=safe or fast picks another
		mathMode = Environment.GetEnvironmentVariable( "BOREALIS_METAL_MATH" ) switch
		{
			"safe" => MTLLibrary.MathSafe,
			"fast" => MTLLibrary.MathFast,
			_ => MTLLibrary.MathRelaxed,
		};

		Mtl = ObjC.CreateSystemDefaultDevice();
		if ( Mtl == 0 ) throw new GpuException( "There's no Metal device" );

		try
		{
			if ( (ObjC.Send( Mtl, Sel.supportsFamily_, MTLGPUFamily.Metal4 ) & 0xFF) == 0 ) throw new GpuException( $"{ObjC.String( ObjC.Send( Mtl, Sel.name ) )} doesn't support Metal 4" );
			CommandQueue = ObjC.Send( Mtl, Sel.newMTL4CommandQueue );
			Timeline = ObjC.Send( Mtl, Sel.newSharedEvent );
			if ( CommandQueue == 0 || Timeline == 0 ) throw new GpuException( "Metal didn't make a command queue" );
			SetLabel( CommandQueue, "Borealis.Gpu" );
			FeedbackBlock = CommitFeedback.MakeBlock( this, out feedbackId );

			var workingSet = (ulong)ObjC.Send( Mtl, Sel.recommendedMaxWorkingSetSize );
			Adapter = new AdapterInfo
			{
				Name = ObjC.String( ObjC.Send( Mtl, Sel.name ) ),
				VendorId = 0x106B,
				DeviceId = 0,
				Integrated = true,
				ApiVersion = "Metal 4",
				DriverVersion = $"macOS {version.Major}.{version.Minor}.{version.Patch}",
				DeviceLocalBytes = workingSet,
			};

			var sampleCounts = 0;
			for ( int samples = 1; samples <= 8; samples <<= 1 )
			{
				if ( ObjC.Send( Mtl, Sel.supportsTextureSampleCount_, samples ) != 0 ) sampleCounts |= samples;
			}

			var rayQuery = SupportsRayQuery();
			Capabilities = new DeviceCapabilities
			{
				AsyncCompute = false,
				DrawIndirectCount = false,
				CountedDrawsUnrolled = false,
				TextureCompressionBC = ObjC.Send( Mtl, Sel.supportsBCTextureCompression ) != 0,
				MaxAnisotropy = 16,
				Timestamps = true,
				PreciseOcclusion = true,
				PipelineStatistics = false,
				HostQueryReset = true,
				TimestampPeriod = MachTickNanoseconds(),
				MaxTextureSize = 16384,
				ColorSampleCounts = sampleCounts,
				UniformAlignment = 16,
				MaxDynamicUniformBuffers = 16,
				MaxComputeGroups = (65535, 65535),
				StorageAlignment = 16,
				BindlessTextures = 65536,
				BindlessSamplers = 2048,
				BindlessStorageTextures = 4096,
				MeshShaders = false,
				PipelineLibraries = false,
				VertexWaveOps = false,
				FragmentWave32 = false,
				RayQuery = rayQuery,
			};

			// Resources are made untracked and kept resident through one residency set on the queue
			var descriptor = ObjC.New( ObjC.Class( "MTLResidencySetDescriptor" ) );
			ObjC.Send( descriptor, Sel.setInitialCapacity_, 4096 );
			nint error = 0;
			residencySet = ObjC.Send( Mtl, Sel.newResidencySetWithDescriptor_error_, descriptor, (nint)(&error) );
			ObjC.Release( descriptor );
			if ( residencySet == 0 ) throw new GpuException( $"Metal didn't make a residency set: {ObjC.Describe( error )}" );
			ObjC.Send( CommandQueue, Sel.addResidencySet_, residencySet );

			translator = new Metal.MslTranslator( options.PipelineCacheFolder );
			graphicsQueue = computeQueue = new DeviceQueue( this );

			Bindless = new BindlessTable( this );
			CreateFrames();
			CreateDefaultViewSet();
			CreateBindlessDefaults();
			if ( rayQuery ) CreateAccelerationDefaults();
		}
		catch
		{
			Release();
			throw;
		}
	}

	[StructLayout( LayoutKind.Sequential )]
	struct MachTimebase { public uint Numer, Denom; }

	[DllImport( "/usr/lib/libSystem.B.dylib" )]
	static extern int mach_timebase_info( out MachTimebase info );

	// Counter heap timestamps are in mach absolute time: 125/3 ns a tick on Apple silicon
	static float MachTickNanoseconds() => mach_timebase_info( out var info ) == 0 && info.Denom != 0 ? (float)info.Numer / info.Denom : 1;

	//
	// Labels
	//

	// NSStrings of labels, kept for the device's life: labels are constants
	readonly Dictionary<string, nint> labelStrings = new();

	/// <summary>The retained <c>NSString</c> for a label, made once per distinct string.</summary>
	internal nint LabelString( string name )
	{
		if ( name is null ) return 0;
		lock ( labelStrings )
		{
			if ( labelStrings.TryGetValue( name, out var text ) ) return text;
			using var pool = new AutoreleasePool();
			text = ObjC.Retain( ObjC.NSString( name.Length <= 80 ? name : "..." + name[^77..] ) );
			labelStrings[name] = text;
			return text;
		}
	}

	/// <summary>Give a Metal object a label debuggers show.</summary>
	internal void SetLabel( nint obj, string name )
	{
		if ( name is null || obj == 0 ) return;
		ObjC.Send( obj, Sel.setLabel_, LabelString( name ) );
	}

	//
	// Messages
	//

	internal void Warn( string id, string text ) => message?.Invoke( new DeviceMessage( MessageSeverity.Warning, id, text ) );

	//
	// Memory
	//

	/// <summary>Bytes of device memory allocated, and the part of it that isn't upload pages.</summary>
	public (long Reserved, long Used) MemoryUsage
	{
		get
		{
			// Upload pages are spare room, not what resources hold
			var allocated = Volatile.Read( ref allocatedBytes );
			return (allocated, Math.Max( allocated - Volatile.Read( ref UploadPageBytes ), 0 ));
		}
	}

	/// <summary>The device's memory in use and its working set, as a line of text.</summary>
	public string DescribeMemory()
	{
		var (used, budget) = DeviceLocalMemory();
		return $"Metal: {used >> 20} MiB of {budget >> 20} MiB";
	}

	/// <summary>The memory in use and the device's recommended working set.</summary>
	public (long Used, long Budget) DeviceLocalMemory() => (Volatile.Read( ref allocatedBytes ), (long)(ulong)ObjC.Send( Mtl, Sel.recommendedMaxWorkingSetSize ));

	/// <summary>The one memory heap Metal has, written into <paramref name="heaps"/>; the number of heaps.</summary>
	public int GetMemoryHeaps( Span<MemoryHeapBudget> heaps )
	{
		if ( heaps.IsEmpty ) return 0;
		var (used, budget) = DeviceLocalMemory();
		heaps[0] = new MemoryHeapBudget { Index = 0, DeviceLocal = true, Size = budget, Budget = budget, Usage = used, Reserved = used, Used = used };
		return 1;
	}

	/// <summary>Every memory block the device holds: none, Metal doesn't expose its allocations.</summary>
	public IReadOnlyList<MemoryMapBlock> MemoryMap() => [];

	/// <summary>The artificial video memory budget, which this device ignores.</summary>
	public long MemoryBudgetLimit
	{
		get => memoryBudgetLimit;
		set => memoryBudgetLimit = Math.Max( value, 0 );
	}

	long memoryBudgetLimit;

	/// <summary>Frames between reads of the driver's memory budget.</summary>
	public const int MemoryBudgetFrames = 30;

	/// <summary>
	/// Allocator figures the tests set (<see cref="Allocator"/>): there's no allocator, so nothing here does anything.
	/// </summary>
	internal sealed class AllocatorStub
	{
		/// <summary>Seconds spares are kept.</summary>
		public double SpareSeconds { get; set; }

		/// <summary>Whether a resource's owner is remembered: no.</summary>
		public void SetOwner( in Allocation memory, ulong owner ) { }
	}

	/// <summary>Where the Vulkan device's allocator is: nothing but the figures the tests set.</summary>
	internal AllocatorStub Allocator { get; } = new();

	//
	// Waiting and teardown
	//

	/// <summary>Wait until the GPU has finished everything submitted.</summary>
	public void WaitIdle()
	{
		Flush();
		if ( IsLost ) return;
		graphicsQueue.Wait( graphicsQueue.Submitted );
	}

	/// <summary>
	/// Wait for the GPU, then free everything. Workers holding a lease (<see cref="TryLease"/>) are waited for first; when one
	/// still holds it after <see cref="WorkerWaitMilliseconds"/>, this returns and the last <see cref="EndLease"/> frees
	/// everything instead.
	/// </summary>
	public void Dispose()
	{
		if ( disposed ) return;
		disposed = true;
		if ( CloseLeases() ) Teardown();
	}

	void Teardown()
	{
		// Pipelines being made on the builder threads finish first: they use the device
		StopBuilding();
		try { WaitIdle(); }
		catch ( GpuException ) { }

		foreach ( var swapChain in swapChains.ToArray() ) swapChain.Dispose();
		Bindless.ForgetDefaults();
		DestroyFrames();
		DestroyQueryPools();
		CollectGarbage( force: true );
		DestroyAllResources();
		Bindless.Dispose();
		Release();
		tornDown = true;
	}

	// What the constructor made: for a failed constructor, and the end of Teardown
	void Release()
	{
		DestroyCaches();
		ObjC.Release( ref residencySet );
		var timeline = Timeline;
		var queue = CommandQueue;
		CommitFeedback.Forget( feedbackId );
		ObjC.Release( timeline );
		ObjC.Release( queue );
		lock ( labelStrings )
		{
			foreach ( var text in labelStrings.Values ) ObjC.Release( text );
			labelStrings.Clear();
		}

		ObjC.Release( Mtl );
	}

	nint residencySet;

	/// <summary>The residency set every resource is in.</summary>
	internal nint ResidencySet => residencySet;
}
