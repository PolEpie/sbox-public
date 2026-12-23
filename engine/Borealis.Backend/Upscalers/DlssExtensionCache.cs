using Borealis.Vulkan;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Borealis.Backend.Upscalers;

/// <summary>
/// Remembers the Vulkan device extensions DLSS asks for. NGX can take over a second to answer, and the device can't be made
/// until it has. The answer only changes with the GPU, its driver or the DLSS libraries, so those are the cache's key.
/// </summary>
internal sealed class DlssExtensionCache( string folder )
{
	const string FileName = "dlss-extensions.txt";

	readonly string path = folder is null ? null : Path.Combine( folder, FileName );
	IReadOnlyList<string> used;
	bool remembered;

	/// <summary>The extensions to enable: what was remembered for this GPU, or NGX's answer.</summary>
	public IReadOnlyList<string> Get( nint instance, nint physicalDevice, AdapterInfo adapter )
	{
		if ( adapter.VendorId != TemporalUpscaler.Nvidia ) return used = [];
		if ( path is not null && Read( path, KeyFor( adapter ) ) is { } names )
		{
			remembered = true;
			return used = names;
		}

		used = TemporalUpscaler.DlssDeviceExtensions( instance, physicalDevice, adapter );
		if ( path is not null ) Write( path, KeyFor( adapter ), used );
		return used;
	}

	/// <summary>
	/// Asks NGX again on a worker if <see cref="Get"/> didn't, and keeps a changed answer for the next start: NGX updates
	/// itself without the driver or our libraries changing. Null when there's nothing to ask.
	/// </summary>
	public Task Refresh( Device gpu )
	{
		if ( used is null || gpu.Adapter.VendorId != TemporalUpscaler.Nvidia ) return null;

		return TemporalUpscaler.StartNgx( gpu, () =>
		{
			if ( !remembered ) return;
			var names = TemporalUpscaler.DlssDeviceExtensions( gpu.Native.Instance, gpu.Native.PhysicalDevice, gpu.Adapter );
			if ( !names.SequenceEqual( used ) ) Write( path, KeyFor( gpu.Adapter ), names );
		} );
	}

	static string KeyFor( AdapterInfo adapter ) => $"1 {adapter.VendorId:x4}-{adapter.DeviceId:x4} {adapter.DriverVersion} {TemporalUpscaler.LibraryStamp}";

	/// <summary>The names kept in <paramref name="path"/> under <paramref name="key"/>; null if there are none, or they're another key's.</summary>
	internal static IReadOnlyList<string> Read( string path, string key )
	{
		try
		{
			if ( !File.Exists( path ) ) return null;
			var lines = File.ReadAllLines( path );
			// The count goes last, so a file cut short isn't taken for a shorter list
			if ( lines.Length < 2 || lines[0] != key || lines[^1] != $"{lines.Length - 2}" ) return null;
			return lines[1..^1];
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	internal static void Write( string path, string key, IReadOnlyList<string> names )
	{
		var temporary = $"{path}.{Environment.ProcessId}.tmp";
		try
		{
			Directory.CreateDirectory( Path.GetDirectoryName( path ) );
			File.WriteAllLines( temporary, [key, .. names, $"{names.Count}"] );
			File.Move( temporary, path, overwrite: true );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			// Asked again next start
		}
	}
}
