using Borealis.Gpu.Metal;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Borealis.Gpu;

/// <summary>
/// Memory a command list lends for data used once (<see cref="CommandList.AllocateUpload"/>): a buffer, an offset into it and
/// the bytes there to write.
/// </summary>
public readonly ref struct UploadAllocation
{
	/// <summary>The buffer it's in.</summary>
	public BufferHandle Buffer { get; init; }

	/// <summary>Where in the buffer it starts.</summary>
	public long Offset { get; init; }

	/// <summary>The bytes to write.</summary>
	public Span<byte> Data { get; init; }

	/// <summary>Where it starts on the GPU.</summary>
	internal ulong Address { get; init; }
}

/// <summary>
/// Records GPU work for the device to submit (<see cref="Device.BeginCommandList"/>): rendering scopes, draws, dispatches,
/// copies and barriers. Metal 4 records into one <c>MTL4CommandBuffer</c> a list, through one encoder at a time (render, or
/// compute, which copies too): a command of another kind ends the open encoder and opens the next. Every encoder begins with a
/// barrier after everything queued before it, across lists too: resources are untracked and a queue's encoders may overlap. Inside
/// a compute encoder the dispatches and copies overlap as well, so <see cref="Barrier(in TextureBarrier)"/> orders them as
/// Vulkan's does. Shaders reach their bindings through an argument table the list owns. A list belongs to the thread that records it.
/// </summary>
public sealed unsafe partial class CommandList
{
	readonly Device device;
	readonly DeviceQueue queue;

	/// <summary>The queue it records for.</summary>
	public QueueType Queue { get; }

	/// <summary>Its name, for debuggers.</summary>
	public string Name { get; private set; }

	internal SyncPoint Submitted;

	/// <summary>The frame (<see cref="Device.FrameNumber"/>) it began in.</summary>
	internal ulong Frame;

	/// <summary>The timeline value <see cref="Device.SubmitLater"/> gave it, committed with it later.</summary>
	internal ulong Value;

	/// <summary>Counts up with every recording: occlusion queries tell the list's recordings apart.</summary>
	internal int RecordingId;

	/// <summary>The <c>MTL4CommandBuffer</c>: made with the list and begun again with each recording.</summary>
	nint commandBuffer;

	/// <summary>The <c>MTL4CommandAllocator</c> its commands are recorded into, reset when the list begins again.</summary>
	nint allocator;

	/// <summary>Whether the command buffer has begun a recording and not ended it.</summary>
	bool begun;

	/// <summary>
	/// The <c>MTL4ArgumentTable</c> every encoder of the list binds its buffers, texture and sampler through: the buffer indices of
	/// <see cref="MetalAbi"/> (0 to 30), one built-in texture and sampler.
	/// </summary>
	nint argumentTable;

	const int MaxBufferBinds = 31;

	/// <summary>
	/// What it has recorded since it began, for profiling: draw calls (an indirect call counts once), pipeline and descriptor
	/// set binds, rendering scopes begun (resumed ones included), barrier calls, those of them that wait for every stage
	/// (<see cref="PipelineStage.AllCommands"/> or <see cref="PipelineStage.AllGraphics"/> as a source), and scopes that
	/// resumed one suspended before.
	/// </summary>
	public (int Draws, int Pipelines, int Sets, int Scopes, int Barriers, int FullBarriers, int Resumed) Counts => (draws, pipelines, setBinds, scopes, barriers, fullBarriers, resumed);

	int draws, pipelines, setBinds, scopes, barriers, fullBarriers, resumed;

	/// <summary>Lists submitted before it since the device was made, plus one, once submitted: its place in submission order.</summary>
	public long SubmitOrder { get; internal set; }

	/// <summary>What its barrier calls held since it began, for profiling (<see cref="BarrierCounts"/>).</summary>
	public BarrierCounts BarrierDetail => barrierDetail;

	BarrierCounts barrierDetail;

	bool recording;

	/// <summary>Whether it has begun and has not been submitted or discarded.</summary>
	public bool IsRecording => recording;

	/// <summary>
	/// The frame (<see cref="Device.FrameNumber"/>) it began in. A list its frame's slot recycled unsubmitted goes back to the
	/// device's spares, and may begin again in a later frame for someone else.
	/// </summary>
	public ulong BeganInFrame => Frame;

	// Whether a rendering scope is open (BeginRendering has run and EndRendering hasn't)
	bool rendering;

	// Whether anything that must not sit between a suspended scope and the one resuming it has been recorded yet, whether the
	// last scope ended suspended
	bool acted;
	bool suspended;

	/// <summary>Its first command is a scope resuming one suspended in the list submitted before it.</summary>
	internal bool StartsResumed { get; private set; }

	/// <summary>It ended with its last scope suspended, for the next list submitted to resume.</summary>
	internal bool EndsSuspended { get; private set; }

	// Ended by End and not submitted since: a submission takes it as it is
	bool endedUnsubmitted;

	// Whether it holds the device's gate (Device.EnterGate) from its beginning until it's submitted: nothing moves under a
	// list that may name what would move
	bool gated;

	internal CommandList( Device device, DeviceQueue queue, QueueType type )
	{
		this.device = device;
		this.queue = queue;
		Queue = type;
	}

	internal void Begin( string name, bool gate = true )
	{
		Name = name;
		gated = gate && device.EnterGate();
		LayoutChangeCount = 0;
		RecordingId++;

		using ( new AutoreleasePool() )
		{
			if ( commandBuffer == 0 ) MakeBuffer();
			else ObjC.Send( allocator, Sel.reset );

			ObjC.Send( commandBuffer, Sel.beginCommandBufferWithAllocator_, allocator );
			begun = true;
			device.SetLabel( commandBuffer, name );
		}

		recording = true;
		rendering = false;
		encoder = 0;
		encoderKind = EncoderKind.None;
		Submitted = default;
		endedUnsubmitted = false;
		draws = pipelines = setBinds = scopes = barriers = fullBarriers = resumed = 0;
		barrierDetail = default;
		acted = suspended = false;
		StartsResumed = EndsSuspended = false;
		openLabels.Clear();
		ResetRendering();
		ResetBindings();
		ResetCopies();
	}

	/// <summary>
	/// End it for a submission: now, or not at all where it was ended already (ended where it was recorded) and not submitted
	/// since. A list submitted or discarded throws, as before.
	/// </summary>
	internal void EndForSubmit()
	{
		if ( recording ) End();
		else if ( !endedUnsubmitted ) throw new InvalidOperationException( "This command list was already submitted or discarded" );
		endedUnsubmitted = false;
	}

	/// <summary>
	/// End its recording now, on the thread that recorded it, for a <see cref="Device.Submit"/> or
	/// <see cref="Device.SubmitLater"/> later, which take it as it is.
	/// </summary>
	public void Close() => End();

	internal void End()
	{
		if ( !recording ) throw new InvalidOperationException( "This command list was already submitted or discarded" );
		try
		{
			if ( rendering ) throw new InvalidOperationException( "Rendering wasn't ended" );
			EndEncoder();
			EndBuffer();
			EndsSuspended = suspended;
			recording = false;
			endedUnsubmitted = true;
		}
		catch
		{
			Discard();
			throw;
		}
	}

	/// <summary>
	/// Give up this recording without submitting it. Call only while you own the list, after all recording has stopped
	/// and before passing it to <see cref="Device.Submit"/> or <see cref="Device.SubmitLater"/>. Its frame recycles it.
	/// </summary>
	public void Discard()
	{
		lock ( queue.SubmitLock )
		{
			// Ended already (closed where it was recorded): only the gate is left to leave
			if ( !recording )
			{
				endedUnsubmitted = false;
				Abandon();
				LeaveGate();
				return;
			}

			AbandonRendering();
			rendering = recording = false;
			Abandon();
			LeaveGate();
		}
	}

	/// <summary>Drop an uncommitted command buffer: end what's open. The list keeps it for the next recording.</summary>
	internal void Abandon()
	{
		EndEncoder();
		EndBuffer();
	}

	/// <summary>End the recording and hand the command buffer to the device to commit; the list keeps it for the next recording.</summary>
	internal nint TakeBuffer()
	{
		EndEncoder();
		EndBuffer();
		return commandBuffer;
	}

	// The command buffer and what it records through, made once: the device's queue reads them while they're in flight, so they're
	// reused rather than released with each recording
	void MakeBuffer()
	{
		commandBuffer = ObjC.Send( device.Mtl, Sel.newCommandBuffer );
		allocator = ObjC.Send( device.Mtl, Sel.newCommandAllocator );

		var descriptor = ObjC.New( ObjC.Class( "MTL4ArgumentTableDescriptor" ) );
		ObjC.Send( descriptor, Sel.setMaxBufferBindCount_, MaxBufferBinds );
		ObjC.Send( descriptor, Sel.setMaxTextureBindCount_, 1 );
		ObjC.Send( descriptor, Sel.setMaxSamplerStateBindCount_, 1 );
		nint error = 0;
		argumentTable = ObjC.Send( device.Mtl, Sel.newArgumentTableWithDescriptor_error_, descriptor, (nint)(&error) );
		ObjC.Release( ref descriptor );

		if ( commandBuffer == 0 || allocator == 0 || argumentTable == 0 )
		{
			ReleaseBuffer();
			throw new GpuException( $"Metal couldn't make a command buffer: {ObjC.Describe( error )}" );
		}
	}

	void EndBuffer()
	{
		if ( !begun ) return;
		begun = false;
		ObjC.Send( commandBuffer, Sel.endCommandBuffer );
	}

	void ReleaseBuffer()
	{
		ObjC.Release( ref commandBuffer );
		ObjC.Release( ref allocator );
		ObjC.Release( ref argumentTable );
	}

	// Its texture barriers in the order recorded, which the device applies to the textures' layouts when it's submitted
	TextureBarrier[] layoutChanges = new TextureBarrier[16];

	/// <summary>Texture barriers recorded (<see cref="LayoutChanges"/>).</summary>
	internal int LayoutChangeCount { get; private set; }

	/// <summary>The texture barriers recorded so far, in order.</summary>
	internal ReadOnlySpan<TextureBarrier> LayoutChanges => layoutChanges.AsSpan( 0, LayoutChangeCount );

	/// <summary>Submitted (or given up): let the device move what it names again.</summary>
	internal void LeaveGate()
	{
		if ( !gated ) return;
		gated = false;
		device.ExitGate();
	}

	/// <summary>
	/// Its frame has finished: reset it for reuse. Its upload pages go back to the device.
	/// </summary>
	internal void Recycle()
	{
		if ( recording ) throw new InvalidOperationException( "A recording command list can't be recycled" );
		LeaveGate();
		RecycleBindings();
		ReleasePages();
	}

	/// <summary>Free what the list holds for good: it's not used again.</summary>
	internal void Destroy()
	{
		LeaveGate();
		EndEncoder();
		EndBuffer();
		ReleaseBuffer();
		DestroyPages();
	}

	void Recording()
	{
		if ( !recording ) throw new InvalidOperationException( "This command list isn't recording" );
	}

	void OutsideRendering( [CallerMemberName] string call = null )
	{
		Recording();
		if ( rendering ) throw new InvalidOperationException( $"{call} isn't allowed while rendering: end rendering first" );
		Act();
	}

	/// <summary>
	/// Work outside rendering is about to be recorded: nothing may sit between a suspended scope and the one resuming it, so
	/// a scope left suspended is ended (a scope here is a pass of its own: nothing to record), and a scope begun after this
	/// can't resume one from the list before.
	/// </summary>
	void Act()
	{
		if ( suspended ) suspended = false;
		acted = true;
	}

	//
	// Encoders: one open at a time, each begun with a barrier after the work queued before it
	//

	enum EncoderKind { None, Render, Compute }

	nint encoder;
	EncoderKind encoderKind;

	// The labels open (BeginLabel), pushed as debug groups on each encoder made while they are
	readonly List<string> openLabels = new();

	/// <summary>The open encoder copies are recorded on: Metal 4's compute encoder, which copies too.</summary>
	nint BlitEncoder() => ComputeEncoder();

	/// <summary>The open compute encoder, ending another kind first.</summary>
	nint ComputeEncoder()
	{
		if ( encoderKind == EncoderKind.Compute ) return encoder;
		EndEncoder();
		using var pool = new AutoreleasePool();
		encoder = ObjC.Retain( ObjC.Send( commandBuffer, Sel.computeCommandEncoder ) );
		encoderKind = EncoderKind.Compute;
		ObjC.Send( encoder, Sel.barrierAfterQueueStages_beforeStages_visibilityOptions_, MTLBarrier.StageAll, MTLBarrier.StageDispatch | MTLBarrier.StageBlit, MTLBarrier.VisibilityDevice );
		ObjC.Send( encoder, Sel.setArgumentTable_, argumentTable );
		NewEncoder();
		return encoder;
	}

	/// <summary>Open a render encoder for <paramref name="descriptor"/> (a <c>MTL4RenderPassDescriptor</c>), ending the open encoder first.</summary>
	nint RenderEncoder( nint descriptor )
	{
		EndEncoder();
		using var pool = new AutoreleasePool();
		encoder = ObjC.Retain( ObjC.Send( commandBuffer, Sel.renderCommandEncoderWithDescriptor_, descriptor ) );
		encoderKind = EncoderKind.Render;
		ObjC.Send( encoder, Sel.barrierAfterQueueStages_beforeStages_visibilityOptions_, MTLBarrier.StageAll, MTLBarrier.StageVertex | MTLBarrier.StageFragment, MTLBarrier.VisibilityDevice );
		ObjC.Send( encoder, Sel.setArgumentTable_atStages_, argumentTable, MTLBarrier.RenderStagesVertexFragment );
		NewEncoder();
		return encoder;
	}

	// A fresh encoder: its label and the open groups, and nothing it was told is set
	void NewEncoder()
	{
		if ( openLabels.Count > 0 )
		{
			ObjC.Send( encoder, Sel.setLabel_, device.LabelString( openLabels[^1] ) );
			foreach ( var label in openLabels ) ObjC.Send( encoder, Sel.pushDebugGroup_, device.LabelString( label ) );
		}
		else if ( Name is not null ) ObjC.Send( encoder, Sel.setLabel_, device.LabelString( Name ) );

		ForgetRenderingState();
		ForgetBindingState();
	}

	/// <summary>End the open encoder, if any.</summary>
	void EndEncoder()
	{
		if ( encoder == 0 ) return;
		for ( int i = 0; i < openLabels.Count; i++ ) ObjC.Send( encoder, Sel.popDebugGroup );
		ObjC.Send( encoder, Sel.endEncoding );
		ObjC.Release( ref encoder );
		encoderKind = EncoderKind.None;
	}

	/// <summary>Whether a render encoder is the open one.</summary>
	bool RenderEncoderOpen => encoderKind == EncoderKind.Render;

	//
	// Debug labels
	//

	/// <summary>
	/// A progress marker: nothing here, the device has no progress markers.
	/// </summary>
	public void Marker( string name ) { }

	/// <summary>Start a named region, which Xcode's Metal System Trace and GPU captures show.</summary>
	public void BeginLabel( string name )
	{
		openLabels.Add( name );
		if ( encoder != 0 ) ObjC.Send( encoder, Sel.pushDebugGroup_, device.LabelString( name ) );
	}

	/// <summary>End the region <see cref="BeginLabel"/> started.</summary>
	public void EndLabel()
	{
		if ( openLabels.Count == 0 ) return;
		openLabels.RemoveAt( openLabels.Count - 1 );
		if ( encoder != 0 ) ObjC.Send( encoder, Sel.popDebugGroup );
	}

	//
	// Recording outside Borealis.Gpu
	//

	/// <summary>The list's Vulkan command buffer: there is none on Metal.</summary>
	public nint BeginNative() => throw new NotSupportedException( "The Metal device has no Vulkan handles" );

	/// <summary>After <see cref="BeginNative"/>: nothing to forget.</summary>
	public void EndNative() { }

	//
	// Timestamps (a counter heap each write goes into) and pipeline statistics (not available on Metal, so nothing is counted)
	//

	const nint PreciseGranularity = 1;

	/// <summary>Reset timestamps before writing them again (outside rendering): they're overwritten, so there's nothing to do.</summary>
	public void ResetTimestamps( TimestampQueries queries, int first, int count ) => OutsideRendering();

	/// <summary>
	/// Write timestamp <paramref name="index"/> once the work before it has passed <paramref name="stage"/>: in a rendering scope
	/// after its vertex or fragment work, else on the compute encoder after the dispatches and copies before it.
	/// </summary>
	public void WriteTimestamp( TimestampQueries queries, int index, PipelineStage stage = PipelineStage.AllCommands )
	{
		Recording();
		if ( (uint)index >= (uint)queries.Count ) throw new ArgumentOutOfRangeException( nameof( index ) );

		if ( rendering )
		{
			var renderEncoder = EnsureRenderEncoder();
			var after = stage == PipelineStage.TopOfPipe ? MTLBarrier.StageVertex : MTLBarrier.StageFragment;
			ObjC.SendFast( renderEncoder, RenderSel.writeTimestamp_afterStage_intoHeap_atIndex_, PreciseGranularity, after, queries.Heap, index );
		}
		else
		{
			Act();
			EndEncoder();
			ObjC.Send( commandBuffer, Sel.writeTimestampIntoHeap_atIndex_, queries.Heap, index );
		}

		queries.Note( index, this );
	}

	/// <summary>Reset pipeline statistics queries before counting into them again (outside rendering).</summary>
	public void ResetQueries( PipelineStatistics queries, int first, int count ) => OutsideRendering();

	/// <summary>Start counting into pipeline statistics query <paramref name="index"/>: nothing is counted.</summary>
	public void BeginQuery( PipelineStatistics queries, int index )
	{
		Recording();
		if ( !rendering ) Act();
	}

	/// <summary>Stop counting into query <paramref name="index"/>.</summary>
	public void EndQuery( PipelineStatistics queries, int index )
	{
		Recording();
		if ( !rendering ) Act();
	}

	//
	// Barriers: an encoder begins after everything queued before it (see ComputeEncoder), so one only matters inside a compute
	// encoder, whose dispatches and copies overlap otherwise. Textures' layouts are kept in the device's books, and what the list
	// asked for counted.
	//

	const ulong FullStages = (ulong)(PipelineStage.AllCommands | PipelineStage.AllGraphics);

	/// <summary>
	/// Order accesses to a texture and move it between layouts: the device's record of its layout changes, and a compute encoder's work is ordered around it.
	/// </summary>
	public void Barrier( in TextureBarrier barrier )
	{
		OutsideRendering();
		EncoderBarrier();
		ref var record = ref device.Get( barrier.Texture );

		// Where it leaves the texture, for the device to follow once the list is submitted (Device.ApplyLayouts)
		if ( !record.External )
		{
			if ( LayoutChangeCount == layoutChanges.Length ) Array.Resize( ref layoutChanges, layoutChanges.Length * 2 );
			layoutChanges[LayoutChangeCount++] = barrier;
		}

		CountBarrier( (ulong)barrier.SourceStage );
		barrierDetail.Images++;
	}

	/// <summary>Order accesses to a buffer.</summary>
	public void Barrier( in BufferBarrier barrier )
	{
		OutsideRendering();
		EncoderBarrier();
		device.Get( barrier.Buffer );
		CountBarrier( (ulong)barrier.SourceStage );
		barrierDetail.Buffers++;
	}

	/// <summary>Order every access of the source stages before the destination stages: no layout changes.</summary>
	public void Barrier( PipelineStage sourceStage, MemoryAccess sourceAccess, PipelineStage destinationStage, MemoryAccess destinationAccess )
	{
		OutsideRendering();
		EncoderBarrier();
		CountBarrier( (ulong)sourceStage );
		barrierDetail.Memory++;
	}

	// Inside a compute encoder, its dispatches and copies overlap: later ones wait for the earlier ones' writes
	void EncoderBarrier()
	{
		if ( encoderKind != EncoderKind.Compute ) return;
		ObjC.Send( encoder, Sel.barrierAfterEncoderStages_beforeEncoderStages_visibilityOptions_, MTLBarrier.StageDispatch | MTLBarrier.StageBlit, MTLBarrier.StageDispatch | MTLBarrier.StageBlit, MTLBarrier.VisibilityDevice );
	}

	void CountBarrier( ulong sourceStages )
	{
		var timed = device.TimesBarriers ? Stopwatch.GetTimestamp() : 0;
		barriers++;
		barrierDetail.Calls++;
		if ( (sourceStages & FullStages) != 0 ) fullBarriers++;
		if ( timed != 0 ) device.AddBarrierTicks( Stopwatch.GetTimestamp() - timed );
	}

	/// <summary>A name for debuggers.</summary>
	public override string ToString() => Name ?? $"{Queue} command list";
}
