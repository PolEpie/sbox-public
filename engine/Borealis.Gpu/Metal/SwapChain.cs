using Borealis.Gpu.Metal;
using System.Diagnostics;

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
/// A window's chain of images to present, a <c>CAMetalLayer</c>'s drawables (<see cref="Device.CreateSwapChain"/>). Each frame:
/// <see cref="Acquire"/> an image, draw into it, <see cref="Device.Submit"/> naming this swap chain, then <see cref="Present"/>.
/// Belongs to the thread that drives frames.
/// </summary>
public sealed unsafe class SwapChain : IDisposable
{
	readonly Device device;
	SwapChainInfo info;
	nint layer;
	nint drawable;
	bool disposed;

	// The drawables' textures the layer recycles, as texture handles: made once per texture
	readonly Dictionary<nint, TextureHandle> handles = new();
	double noDrawableSince = -1;

	/// <summary>The images' format.</summary>
	public Format Format { get; private set; }

	/// <summary>The images' width.</summary>
	public int Width { get; private set; }

	/// <summary>The images' height.</summary>
	public int Height { get; private set; }

	/// <summary>How presentation is paced now.</summary>
	public PresentMode PresentMode { get; private set; }

	/// <summary>How many images the layer cycles through.</summary>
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

	/// <summary>Whether presents go through a thread of their own: they never do here, so this is only remembered.</summary>
	public bool PresentOnThread { get; set; }

	internal SwapChain( Device device, in SwapChainInfo info )
	{
		if ( info.Surface.Type != SurfaceSource.Kind.Metal || info.Surface.Window == 0 ) throw new GpuException( "The Metal device presents through a CAMetalLayer (SurfaceSource.Metal)" );
		this.device = device;
		this.info = info;
		using var pool = new AutoreleasePool();
		layer = ObjC.Retain( info.Surface.Window );

		ImageCount = Math.Clamp( info.ImageCount == 0 ? 3 : info.ImageCount, 2, 3 );
		var pixelFormat = info.Linear ? MTLPixelFormat.BGRA8Unorm : MTLPixelFormat.BGRA8UnormSrgb;
		Format = info.Linear ? Format.BGRA8Unorm : Format.BGRA8Srgb;
		ObjC.Send( layer, Sel.setDevice_, device.Mtl );
		ObjC.Send( layer, Sel.setPixelFormat_, pixelFormat );
		ObjC.Send( layer, Sel.setFramebufferOnly_, 0 );
		ObjC.Send( layer, Sel.setMaximumDrawableCount_, ImageCount );
		ObjC.Send( layer, Sel.setAllowsNextDrawableTimeout_, 1 );

		// The layer's drawables are resident for the queue as long as the layer is
		ObjC.Send( device.CommandQueue, Sel.addResidencySet_, ObjC.Send( layer, Sel.residencySet ) );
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
		ReleaseDrawable();
		DropHandles();
		Width = Math.Max( width, 0 );
		Height = Math.Max( height, 0 );
		ObjC.Send( layer, Sel.setDrawableSize_, new CGSize( Width, Height ) );
	}

	/// <summary>Pace presentation differently from now on (vsync switched). Not while an image is acquired.</summary>
	public void SetPresentMode( PresentMode mode )
	{
		if ( Current.IsValid ) throw new InvalidOperationException( "An image is acquired" );
		if ( info.PresentMode == mode ) return;
		SetPace( mode );
	}

	/// <summary>
	/// Take the next image to draw into. Returns false, with no image, while the window is minimised or no image came back.
	/// </summary>
	public bool Acquire( out TextureHandle image )
	{
		image = default;
		if ( Current.IsValid ) throw new InvalidOperationException( "The last acquired image wasn't presented" );
		if ( Width == 0 || Height == 0 ) return false;
		device.ThrowIfLost( "nextDrawable" );

		using var pool = new AutoreleasePool();
		var next = ObjC.Send( layer, Sel.nextDrawable );
		if ( next == 0 )
		{
			// The layer gives up after a second: a swap chain that never gets an image is a stuck display
			var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
			if ( noDrawableSince < 0 ) noDrawableSince = now;
			else if ( now - noDrawableSince >= device.HangSeconds ) device.MarkLost( $"No swap chain image came back in {now - noDrawableSince:F0} s" );
			return false;
		}

		noDrawableSince = -1;
		drawable = ObjC.Retain( next );
		var texture = ObjC.Send( drawable, Sel.texture );
		if ( !handles.TryGetValue( texture, out var handle ) )
		{
			var size = new TextureInfo
			{
				Width = (int)ObjC.Send( texture, Sel.width ),
				Height = (int)ObjC.Send( texture, Sel.height ),
				Depth = 1,
				Layers = 1,
				Mips = 1,
				Samples = 1,
				Dimension = TextureDimension.Texture2D,
				Format = Format,
				Usage = TextureUsage.ColorTarget | TextureUsage.CopyDestination,
				Name = "Swap chain",
			};

			handle = device.AddExternalTexture( texture, size, ObjC.Send( texture, Sel.pixelFormat ) );
			handles[texture] = handle;
		}

		SubmitsForImage = 0;
		device.RememberEvent( "acquired image:", (long)texture );
		Current = image = handle;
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

		// The present goes on the queue after the image's work: the display takes the drawable once the queue has finished it, and
		// the CPU doesn't wait for that
		device.Flush();
		device.RememberEvent( "presenting", 0 );
		if ( drawable != 0 && !device.IsLost )
		{
			ObjC.Send( device.CommandQueue, Sel.signalDrawable_, drawable );
			ObjC.Send( drawable, Sel.present );
		}

		ReleaseDrawable();
		Current = default;
	}

	/// <summary>The device submitted a list for the current image.</summary>
	internal void NoteSubmitted() => SubmitsForImage++;

	/// <summary>The queue waits for the image's drawable before the first work that draws into it: the display may still be reading it.</summary>
	internal void WaitForDrawable()
	{
		if ( drawable != 0 ) ObjC.Send( device.CommandQueue, Sel.waitForDrawable_, drawable );
	}

	void ReleaseDrawable() => ObjC.Release( ref drawable );

	void DropHandles()
	{
		foreach ( var handle in handles.Values ) device.RemoveExternalTexture( handle );
		handles.Clear();
		Current = default;
	}

	/// <summary>Wait for the GPU and let the layer go.</summary>
	public void Dispose()
	{
		if ( disposed ) return;
		disposed = true;
		device.WaitIdle();
		ReleaseDrawable();
		DropHandles();
		ObjC.Send( device.CommandQueue, Sel.removeResidencySet_, ObjC.Send( layer, Sel.residencySet ) );
		ObjC.Release( ref layer );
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
