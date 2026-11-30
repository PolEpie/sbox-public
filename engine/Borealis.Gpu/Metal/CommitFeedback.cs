using System.Runtime.InteropServices;

namespace Borealis.Gpu.Metal;

/// <summary>
/// The completion block Metal 4 calls when a commit finishes (<c>MTL4CommitOptions addFeedbackHandler:</c>): a command buffer that
/// ended in error takes the device as lost. Made without a native shim, as a global block (<c>_NSConcreteGlobalBlock</c>, which
/// <c>Block_copy</c> leaves as it is) laid out as the runtime's <c>Block_literal</c>, its invoke a managed function pointer and
/// one word after the descriptor pointer naming the device. A device's block is never freed: Metal may call it after the device
/// is gone, and it names the device through a registry that forgets it.
/// </summary>
internal static unsafe class CommitFeedback
{
	const int BlockIsGlobal = 1 << 28;

	// Block_literal: isa, flags, reserved, invoke, descriptor, then the device's id
	const int BlockBytes = 40;

	// Block_descriptor: reserved, size
	const int DescriptorBytes = 16;

	static readonly nint globalBlockClass = NativeLibrary.GetExport( NativeLibrary.Load( "/usr/lib/libSystem.B.dylib" ), "_NSConcreteGlobalBlock" );

	static readonly nint OptionsClass = ObjC.Class( "MTL4CommitOptions" );

	static readonly Dictionary<long, WeakReference<Device>> devices = new();
	static long nextId;

	/// <summary>The block that reports a commit's errors to <paramref name="device"/>; it's never freed.</summary>
	public static nint MakeBlock( Device device, out long id )
	{
		lock ( devices )
		{
			id = ++nextId;
			devices[id] = new WeakReference<Device>( device );
		}

		var descriptor = (long*)NativeMemory.AllocZeroed( DescriptorBytes );
		descriptor[1] = BlockBytes;

		var block = (byte*)NativeMemory.AllocZeroed( BlockBytes );
		*(nint*)block = globalBlockClass;
		*(int*)(block + 8) = BlockIsGlobal;
		*(nint*)(block + 16) = (nint)(delegate* unmanaged<nint, nint, void>)&Invoke;
		*(nint*)(block + 24) = (nint)descriptor;
		*(long*)(block + 32) = id;

		return (nint)block;
	}

	/// <summary>
	/// Commit options that report to <paramref name="block"/>: retained, for one commit (Metal calls a handler for the first commit
	/// that uses the options only). Release them after.
	/// </summary>
	public static nint NewOptions( nint block )
	{
		var options = ObjC.New( OptionsClass );
		ObjC.Send( options, Sel.addFeedbackHandler_, block );
		return options;
	}

	/// <summary>Stop naming a device: a block Metal calls after it finds nothing to report to.</summary>
	public static void Forget( long id )
	{
		lock ( devices ) devices.Remove( id );
	}

	[UnmanagedCallersOnly]
	static void Invoke( nint block, nint feedback )
	{
		try
		{
			var error = ObjC.Send( feedback, Sel.error );
			Device device;
			lock ( devices )
			{
				if ( !devices.TryGetValue( *(long*)(block + 32), out var weak ) || !weak.TryGetTarget( out device ) ) return;
			}

			if ( error == 0 )
			{
				device.NoteGpuInterval( ObjC.SendDouble( feedback, Sel.GPUStartTime ), ObjC.SendDouble( feedback, Sel.GPUEndTime ) );
				return;
			}

			device.MarkLost( $"A command buffer finished with an error: {ObjC.Describe( error )}", byDriver: true );
		}
		catch
		{
			// Nothing may unwind into Metal's queue
		}
	}
}
