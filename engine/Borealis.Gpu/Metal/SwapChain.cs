using Borealis.Gpu.Metal;
using System.Diagnostics;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// A window's swap chain (<see cref="Device.CreateSwapChain"/>).
/// </summary>
public struct SwapChainInfo
{
	/// <summary>The window it presents to.</summary>
	public SurfaceSource Surface;

	/// <summary>The size to start at; the surface's own size wins where it has one.</summary>
	public int Width, Height;

	/// <summary>How presentation is paced.</summary>
	public PresentMode PresentMode;

	/// <summary>Images to ask for; 0 for 3.</summary>
	public int ImageCount;

	/// <summary>
	/// Prefer a linear (UNORM) format, for applications that encode sRGB themselves. Off by default: images are sRGB, so
	/// linear output is encoded on write.
	/// </summary>
	public bool Linear;
}

/// <summary>
/// A window's chain of images to present (<see cref="Device.CreateSwapChain"/>). Each frame: <see cref="Acquire"/> an image, draw
/// into it, <see cref="Device.Submit"/> naming this swap chain, then <see cref="Present"/>. Belongs to the thread that drives frames.
/// The images are the swap chain's own; a thread of its own copies each to a <c>CAMetalLayer</c> drawable once the GPU has drawn it,
/// so the thread that drives frames never waits for the display to give a drawable back.
/// </summary>
public sealed unsafe class SwapChain : IDisposable
{
	readonly Device device;
	SwapChainInfo info;
	nint layer;
	bool disposed;

	// The images drawn into, each with the command buffer that copies it to a drawable
	TextureHandle[] images = [];
	nint[] natives = [];
	nint[] allocators = [];
	nint[] buffers = [];

	// The present sequence number last queued for each image: its image is free once the presenter has signalled that number
	ulong[] queuedPresent = [];
	int slot;
	int nextSlot;

	// The presenter: a thread that waits for a frame's GPU work, takes a drawable (which waits for the display), copies the image
	// into it on a queue of its own and presents it
	readonly record struct PresentRequest( int Slot, ulong WaitValue, ulong Sequence );

	readonly System.Collections.Concurrent.BlockingCollection<PresentRequest> requests = new();
	readonly nint presentQueue;
	readonly nint presented;
	Thread presenter;
	ulong presentSequence;
	double noDrawableSince = -1;

	/// <summary>The images' format.</summary>
	public Format Format { get; private set; }

	/// <summary>The images' width.</summary>
	public int Width { get; private set; }

	/// <summary>The images' height.</summary>
	public int Height { get; private set; }

	/// <summary>How presentation is paced now.</summary>
	public PresentMode PresentMode { get; private set; }

	/// <summary>How many images the swap chain cycles through.</summary>
	public int ImageCount { get; private set; }

	/// <summary>The image <see cref="Acquire"/> returned and <see cref="Present"/> hasn't presented yet.</summary>
	public TextureHandle Current { get; private set; }

	internal bool HasImage => Current.IsValid;

	/// <summary>Submissions made for the current image.</summary>
	internal int SubmitsForImage;

	/// <summary>Images presented with nothing submitted for them since they were acquired, which cleared them first.</summary>
	public int PresentsWithoutSubmit { get; private set; }

	/// <summary>Submissions for an image already submitted for, which went as ordinary ones.</summary>
	public int RepeatedSubmits { get; internal set; }

	/// <summary>Whether presents go through a thread of their own: they always do here, so this is only remembered.</summary>
	public bool PresentOnThread { get; set; }

	/// <summary>Whether the present thread hasn't taken up the last present handed to it yet.</summary>
	public bool Presenting => requests.Count > 0;

	/// <summary>Whether a present waits for its frame to be drawn: never here, a thread of the swap chain's does.</summary>
	internal bool PresentWaitsForGpu => false;

	internal SwapChain( Device device, in SwapChainInfo info )
	{
		if ( info.Surface.Type != SurfaceSource.Kind.Metal || info.Surface.Window == 0 ) throw new GpuException( "The Metal device presents through a CAMetalLayer (SurfaceSource.Metal)" );
		this.device = device;
		this.info = info;
		using var pool = new AutoreleasePool();
		layer = ObjC.Retain( info.Surface.Window );

		// One image more than the layer has drawables: the frame thread has one to draw into while the layer's are with the display
		ImageCount = Math.Clamp( info.ImageCount == 0 ? 3 : info.ImageCount, 2, 3 ) + 1;
		var pixelFormat = info.Linear ? MTLPixelFormat.BGRA8Unorm : MTLPixelFormat.BGRA8UnormSrgb;
		Format = info.Linear ? Format.BGRA8Unorm : Format.BGRA8Srgb;
		ObjC.Send( layer, Sel.setDevice_, device.Mtl );
		ObjC.Send( layer, Sel.setPixelFormat_, pixelFormat );
		ObjC.Send( layer, Sel.setFramebufferOnly_, 0 );
		ObjC.Send( layer, Sel.setMaximumDrawableCount_, 3 );
		ObjC.Send( layer, Sel.setAllowsNextDrawableTimeout_, 1 );

		presentQueue = ObjC.Send( device.Mtl, Sel.newMTL4CommandQueue );
		presented = ObjC.Send( device.Mtl, Sel.newSharedEvent );
		if ( presentQueue == 0 || presented == 0 ) throw new GpuException( "Metal didn't make a presentation queue" );
		device.SetLabel( presentQueue, "Borealis.Gpu present" );

		// The images are resident for the presenter's queue as they are for the device's, and so are the layer's drawables
		ObjC.Send( presentQueue, Sel.addResidencySet_, device.ResidencySet );
		ObjC.Send( presentQueue, Sel.addResidencySet_, ObjC.Send( layer, Sel.residencySet ) );
		SetPace( info.PresentMode );
		Resize( info.Width, info.Height, wait: false );
		device.Register( this );
	}

	void SetPace( PresentMode mode )
	{
		// Fifo waits for the display's vertical blank; every other mode presents as soon as it can
		var fifo = mode == PresentMode.Fifo;
		ObjC.Send( layer, Sel.setDisplaySyncEnabled_, fifo ? 1 : 0 );
		PresentMode = fifo ? PresentMode.Fifo : PresentMode.Immediate;
		info.PresentMode = mode;
	}

	/// <summary>Make the images a new size: after the window resizes. Waits for the GPU.</summary>
	public void Resize( int width, int height ) => Resize( width, height, wait: true );

	void Resize( int width, int height, bool wait )
	{
		if ( wait ) device.WaitIdle();
		WaitForPresents();
		DestroyImages();
		Width = Math.Max( width, 0 );
		Height = Math.Max( height, 0 );
		ObjC.Send( layer, Sel.setDrawableSize_, new CGSize( Width, Height ) );
		if ( Width > 0 && Height > 0 ) CreateImages();
	}

	/// <summary>Pace presentation differently from now on (vsync switched). Not while an image is acquired.</summary>
	public void SetPresentMode( PresentMode mode )
	{
		if ( Current.IsValid ) throw new InvalidOperationException( "An image is acquired" );
		if ( info.PresentMode == mode ) return;
		WaitForPresents();
		SetPace( mode );
	}

	void CreateImages()
	{
		images = new TextureHandle[ImageCount];
		natives = new nint[ImageCount];
		allocators = new nint[ImageCount];
		buffers = new nint[ImageCount];
		queuedPresent = new ulong[ImageCount];
		slot = nextSlot = 0;

		for ( var i = 0; i < ImageCount; i++ )
		{
			images[i] = device.CreateTexture( new TextureInfo
			{
				Width = Width,
				Height = Height,
				Depth = 1,
				Layers = 1,
				Mips = 1,
				Samples = 1,
				Dimension = TextureDimension.Texture2D,
				Format = Format,
				Usage = TextureUsage.ColorTarget | TextureUsage.CopyDestination,
				Name = "Swap chain",
			} );

			natives[i] = device.Get( images[i] ).Image;
			buffers[i] = ObjC.Send( device.Mtl, Sel.newCommandBuffer );
			allocators[i] = ObjC.Send( device.Mtl, Sel.newCommandAllocator );
			if ( buffers[i] == 0 || allocators[i] == 0 ) throw new GpuException( "Metal couldn't make a command buffer for the swap chain" );
		}
	}

	void DestroyImages()
	{
		foreach ( var image in images ) device.Destroy( image );
		for ( var i = 0; i < buffers.Length; i++ )
		{
			ObjC.Release( ref buffers[i] );
			ObjC.Release( ref allocators[i] );
		}

		images = [];
		natives = [];
		allocators = [];
		buffers = [];
		queuedPresent = [];
		Current = default;
	}

	ulong Presented => (ulong)ObjC.Send( presented, Sel.signaledValue );

	// Wait for the presenter to have taken <value>'s frame; a display that never takes one is taken as a stuck device
	bool WaitForPresent( ulong value )
	{
		if ( value == 0 || Presented >= value ) return true;
		var start = Stopwatch.GetTimestamp();
		while ( !device.IsLost )
		{
			if ( (ObjC.Send( presented, Sel.waitUntilSignaledValue_timeoutMS_, (nint)value, 500 ) & 0xFF) != 0 ) return true;
			var waited = Stopwatch.GetElapsedTime( start ).TotalSeconds;
			if ( waited >= device.HangSeconds )
			{
				device.MarkLost( $"The display took no swap chain image in {waited:F0} s" );
				return false;
			}
		}

		return false;
	}

	void WaitForPresents() => WaitForPresent( presentSequence );

	/// <summary>
	/// Take the next image to draw into. Returns false, with no image, while the window is minimised or the images are still
	/// with the display.
	/// </summary>
	public bool Acquire( out TextureHandle image )
	{
		image = default;
		if ( Current.IsValid ) throw new InvalidOperationException( "The last acquired image wasn't presented" );
		if ( Width == 0 || Height == 0 || images.Length == 0 ) return false;
		device.ThrowIfLost( "Acquire" );

		var next = nextSlot;
		if ( !WaitForPresent( queuedPresent[next] ) ) return false;

		slot = next;
		nextSlot = (next + 1) % images.Length;
		SubmitsForImage = 0;
		device.RememberEvent( "acquired image:", slot );
		Current = image = images[slot];
		return true;
	}

	/// <summary>
	/// Present the acquired image after its submission finishes. If nothing was submitted, present a clear image.
	/// </summary>
	public void Present()
	{
		if ( !Current.IsValid ) throw new InvalidOperationException( "No image was acquired" );

		// Nothing was submitted for the image: clear it, so what's presented is defined
		if ( SubmitsForImage == 0 && !device.IsLost )
		{
			PresentsWithoutSubmit++;
			device.RememberEvent( "present without a submission for the image:", 0 );
			device.Warn( "Borealis.Gpu.PresentWithoutSubmit", "A swap chain image was presented with nothing submitted for it since it was acquired; it was cleared before presentation" + (PresentsWithoutSubmit == 1 ? " (first time, from:\n" + Environment.StackTrace + ")" : "") );
			var list = device.BeginCommandList( QueueType.Graphics, "Present without a frame" );
			try
			{
				list.Barrier( TextureBarrier.Transition( Current, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
				list.BeginRendering( [ColorTarget.Of( Current, new System.Numerics.Vector4( 0, 0, 0, 1 ) )] );
				list.EndRendering();
				list.Barrier( TextureBarrier.Transition( Current, ImageLayout.ColorTarget, ImageLayout.Present, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.BottomOfPipe, MemoryAccess.None ) );
			}
			catch
			{
				list.Discard();
				throw;
			}

			device.Submit( list, default, this );
		}

		// The presenter takes it from here, once the image's work is done: the CPU doesn't wait for that, nor for the display
		device.Flush();
		device.RememberEvent( "presenting", 0 );
		var request = new PresentRequest( slot, device.GraphicsFlushed, ++presentSequence );
		queuedPresent[slot] = request.Sequence;
		Current = default;
		if ( presenter is null )
		{
			presenter = new Thread( PresentLoop ) { IsBackground = true, Name = "Borealis.Gpu present" };
			presenter.Start();
		}

		requests.Add( request );
	}

	/// <summary>The device submitted a list for the current image.</summary>
	internal void NoteSubmitted() => SubmitsForImage++;

	void PresentLoop()
	{
		foreach ( var request in requests.GetConsumingEnumerable() )
		{
			try
			{
				using var pool = new AutoreleasePool();
				PresentOne( request );
			}
			catch ( Exception e )
			{
				device.Warn( "Borealis.Gpu.PresentFailed", $"A swap chain image couldn't be presented: {e.Message}" );
			}
			finally
			{
				// Whatever happened, the image is free again
				ObjC.Send( presentQueue, Sel.signalEvent_value_, presented, (nint)request.Sequence );
			}
		}
	}

	void PresentOne( in PresentRequest request )
	{
		// The frame's work is done first: a drawable is held from here until it is presented, and waiting for the work with
		// one in hand would keep the display from using it
		if ( request.WaitValue != 0 ) device.WaitGraphics( request.WaitValue );
		if ( device.IsLost ) return;

		var drawable = ObjC.Send( layer, Sel.nextDrawable );
		if ( drawable == 0 )
		{
			// The layer gives up after a second: a swap chain that never gets an image is a stuck display
			var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
			if ( noDrawableSince < 0 ) noDrawableSince = now;
			else if ( now - noDrawableSince >= device.HangSeconds ) device.MarkLost( $"No swap chain image came back in {now - noDrawableSince:F0} s" );
			return;
		}

		noDrawableSince = -1;
		var texture = ObjC.Send( drawable, Sel.texture );
		var allocator = allocators[request.Slot];
		var buffer = buffers[request.Slot];
		ObjC.Send( allocator, Sel.reset );
		ObjC.Send( buffer, Sel.beginCommandBufferWithAllocator_, allocator );
		var encoder = ObjC.Send( buffer, Sel.computeCommandEncoder );
		ObjC.SendCopyTexture( encoder, Sel.copyFromTexture_sourceSlice_sourceLevel_sourceOrigin_sourceSize_toTexture_destinationSlice_destinationLevel_destinationOrigin_,
			natives[request.Slot], 0, 0, default, new MTLSize { Width = Width, Height = Height, Depth = 1 }, texture, 0, 0, default );
		ObjC.Send( encoder, Sel.endEncoding );
		ObjC.Send( buffer, Sel.endCommandBuffer );

		// The display may still be reading the drawable: the copy waits for it
		ObjC.Send( presentQueue, Sel.waitForDrawable_, drawable );
		var options = CommitFeedback.NewOptions( device.FeedbackBlock );
		ObjC.Send( presentQueue, Sel.commit_count_options_, (nint)(&buffer), 1, options );
		ObjC.Release( options );
		ObjC.Send( presentQueue, Sel.signalDrawable_, drawable );
		ObjC.Send( drawable, Sel.present );
	}

	/// <summary>Wait for the GPU and the presenter, and let the layer go.</summary>
	public void Dispose()
	{
		if ( disposed ) return;
		disposed = true;
		device.WaitIdle();
		WaitForPresents();
		requests.CompleteAdding();
		presenter?.Join();
		DestroyImages();
		ObjC.Release( ref layer );
		ObjC.Release( presentQueue );
		ObjC.Release( presented );
		device.Unregister( this );
	}
}

public sealed partial class Device
{
	/// <summary>
	/// Create a swap chain for a window: a <c>CAMetalLayer</c> (<see cref="SurfaceSource.Metal"/>).
	/// </summary>
	public SwapChain CreateSwapChain( in SwapChainInfo info ) => new( this, info );
}
