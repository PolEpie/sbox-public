using System;
using Borealis.Backend;
using Borealis.Slang;
using Borealis.Slang.Native;
using System.IO;
using System.Threading;

namespace Editor;

/// <summary>
/// A game project's own shaders (every <c>.shader</c> under its assets: Slang surfaces, raw modules and pass modules, and VFX
/// shaders as the modules they convert to), compiled
/// offline into <c>name.shader_c</c> beside each (<see cref="OfflineShaders.CompileGameShaderAsync"/>) when the project
/// loads, when one of them (or a header they include) is saved, and before publishing, which ships them with their
/// sources. Players' devices read the offline compile instead of compiling the shader on its first draw.
/// </summary>
internal static class GameSlangShaders
{
	static Task running;
	static bool again;

	internal static void ConfigureWorkers()
	{
		SlangCompiler.CompileThreads = Environment.ProcessorCount;
		SlangWorkers.EditorMemoryBudget = AvailableShaderMemory;
	}

	// Called under the worker queue lock. Sample once per half second, including during long builds.
	static long nextSample;
	static long budget;

	static long AvailableShaderMemory()
	{
		var now = Environment.TickCount64;
		if ( now < nextSample ) return budget;

		var (physical, commit) = EditorContentBuild.AvailableMemory();
		var available = Math.Min( physical, commit );
		if ( OperatingSystem.IsLinux() )
		{
			const string prefix = "MemAvailable:";
			try
			{
				foreach ( var line in File.ReadLines( "/proc/meminfo" ) )
				{
					if ( !line.StartsWith( prefix, StringComparison.Ordinal ) ) continue;
					if ( long.TryParse( line.AsSpan( prefix.Length ).TrimEnd( " kB" ), out var kib ) ) available = kib << 10;
					break;
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
		}

		if ( available == long.MaxValue )
		{
			// Without a live OS reading, only use the last GC sample to reduce the old eight-worker limit.
			var memory = GC.GetGCMemoryInfo();
			available = memory.MemoryLoadBytes > 0 ? memory.TotalAvailableMemoryBytes - memory.MemoryLoadBytes : 0;
			available = Math.Min( available, EditorContentBuild.MemoryReserve + 8 * SlangWorkers.BytesPerWorker );
		}

		nextSample = now + 500;
		return budget = available - EditorContentBuild.MemoryReserve;
	}

	/// <summary>Whether the project's shaders are compiling.</summary>
	internal static bool IsCompiling => running is { IsCompleted: false };

	static string GameFolder => Path.GetFullPath( EngineFileSystem.Root.GetFullPath( "/" ) );

	/// <summary>The asset folders of the active projects.</summary>
	static IEnumerable<string> Folders() => Project.All.Where( p => p.Active && p.HasAssetsPath() ).Select( p => Path.GetFullPath( p.GetAssetsPath() ) ).Distinct( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The active projects' content as the Slang compiler's content roots: where their shaders' includes are found, as a
	/// shader includes a header by its content path, and what a compile names the sources it embeds by. Every compile of a
	/// project's shaders must see the same roots, or each rewrites the other's compiled file.
	/// </summary>
	internal static IReadOnlyList<string> UseProjectContentRoots()
	{
		var folders = Folders().ToList();
		SlangCompiler.ContentRoots = folders;

		// Compiles run on workers, so the projects are read here. Not the content build's staging, which it empties
		var temporaries = Project.All.Where( p => p.Active && p.HasAssetsPath() )
			.Select( p => (Assets: Path.GetFullPath( p.GetAssetsPath() ) + Path.DirectorySeparatorChar, Temporary: Path.Combine( Sandbox.ContentBuild.ContentRoots.ProjectState( p.GetRootPath() ), "shaders" )) )
			.ToArray();
		OfflineShaders.TemporaryFolder = file =>
		{
			var path = Path.GetFullPath( file );
			return temporaries.FirstOrDefault( x => path.StartsWith( x.Assets, StringComparison.OrdinalIgnoreCase ) ).Temporary;
		};
		return folders;
	}

	/// <summary>
	/// Whether the file at <paramref name="file"/> is shader source (<c>.slang</c>, <c>.slangh</c>, any <c>.shader</c>, or the
	/// <c>.hlsl</c> and <c>.fxc</c> files VFX shaders include), not an offline compile.
	/// </summary>
	internal static bool IsSource( string file ) =>
		ShaderFormat.IsSlangSourcePath( file ) || file.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase )
		|| file.EndsWith( ".hlsl", StringComparison.OrdinalIgnoreCase ) || file.EndsWith( ".fxc", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// A content file changed: when it's a project's shader source, compile that project's shaders again (what didn't change
	/// is current and skipped). A change during a compile starts another after it.
	/// </summary>
	internal static void Changed( string filename )
	{
		if ( !IsSource( filename ) ) return;
		var full = FileSystem.Content.GetFullPath( filename );
		if ( full is null || !Folders().Any( f => Path.GetFullPath( full ).StartsWith( f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) ) ) return;

		if ( running is { IsCompleted: false } )
		{
			again = true;
			return;
		}

		running = CompileAndDescribeAsync();
	}

	static readonly Dictionary<string, string> described = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// <see cref="CompileAsync"/>, then game code compiled again for each project whose surfaces' descriptions changed, so
	/// its typed classes (Sandbox.Generator's SurfaceClassWriter) follow the shaders.
	/// </summary>
	static async Task CompileAndDescribeAsync()
	{
		await CompileAsync();
		await DescribeAsync( recompile: true );
	}

	/// <summary>
	/// Whether <paramref name="source"/>'s compile can be drawn with, however old the engine it's from: it loads, and the
	/// shader hasn't been edited since, so what materials set still fits it.
	/// </summary>
	internal static bool CanDraw( string source )
	{
		try
		{
			var compiled = SlangOutput.PathOf( source );
			if ( !File.Exists( compiled ) || File.GetLastWriteTimeUtc( compiled ) < File.GetLastWriteTimeUtc( source ) ) return false;
			Borealis.ShaderRuntime.PrecompiledShaderArchive.Load( compiled );
			return true;
		}
		catch ( Exception e ) when ( e is InvalidDataException or IOException or UnauthorizedAccessException )
		{
			return false;
		}
	}

	/// <summary>
	/// As the project loads: its out of date shaders compiled while the editor opens, their materials drawing with the
	/// compile they had until then, and what its surfaces' classes are made from noted.
	/// </summary>
	internal static void Startup()
	{
		OfflineShaders.GameWarning ??= message => Log.Warning( message );
		running = StartupAsync();
	}

	static async Task StartupAsync()
	{
		var timer = FastTimer.StartNew();
		try
		{
			await CompileAsync();
			await DescribeAsync( recompile: false );
		}
		catch ( Exception e )
		{
			Log.Error( e, "Couldn't compile the project's shaders" );
			return;
		}

		if ( timer.ElapsedSeconds > 2 ) Log.Info( $"Compiled the project's shaders in the background in {timer.ElapsedSeconds:0.0}s" );
	}

	static async Task DescribeAsync( bool recompile )
	{
		foreach ( var project in Project.All.Where( p => p.Active && p.HasAssetsPath() && p.Compiler is not null ) )
		{
			var folder = Path.GetFullPath( project.GetAssetsPath() );
			var now = await Task.Run( () => string.Join( "\n", OfflineShaders.DescribeGameSurfaces( GameFolder, folder ).Select( d => d.Path + "\n" + d.Description ) ) );
			var before = described.GetValueOrDefault( folder );
			described[folder] = now;
			if ( recompile && before != now ) project.Compiler.MarkForRecompile();
		}
	}

	/// <summary>Compile every active project's Slang shaders whose offline compile is missing or out of date; how many failed.</summary>
	internal static async Task<int> CompileAsync( CancellationToken cancel = default )
	{
		var failed = 0;
		do
		{
			again = false;
			failed = 0;
			foreach ( var folder in UseProjectContentRoots() )
			{
				failed += await Task.Run( () => OfflineShaders.CompileGameShadersAsync( GameFolder, folder, Report, SlangWorkers.WorkerLimit, Finished, cancel ), cancel );
			}
		}
		while ( again && !cancel.IsCancellationRequested );

		return failed;
	}

	static void Report( string message )
	{
		if ( message.EndsWith( $": {OfflineResult.Compiled}", StringComparison.Ordinal ) ) Log.Info( message );
		else Log.Warning( message );
	}

	/// <summary>
	/// A shader's result goes in the compile status with those the editor compiles, with what its compile logged, and its
	/// compile to the devices, whose materials keep the shader they loaded until they're given the new one.
	/// </summary>
	static void Finished( string path, OfflineResult result, IReadOnlyList<string> log )
	{
		if ( result == OfflineResult.Compiled && RenderBackend.TakesCompiledShaders
			&& Folders().FirstOrDefault( f => path.StartsWith( f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) ) is { } folder )
		{
			RenderBackend.ShaderCompiledEverywhere( Path.GetRelativePath( folder, path ).Replace( '\\', '/' ), File.ReadAllBytes( SlangOutput.PathOf( path ) ) );
		}

		MainThread.Queue( () =>
		{
			if ( result == OfflineResult.Compiled ) EditorContentBuild.Published( [SlangOutput.PathOf( path )] );
			ShaderCompiles.Finished( path, result != OfflineResult.Failed, log );
		} );
	}

	/// <summary>A project folder's Slang files to ship: sources, headers and their offline compiles, as (absolute, relative) paths.</summary>
	internal static IEnumerable<(string Absolute, string Relative)> PublishFiles( string folder )
	{
		if ( !Directory.Exists( folder ) ) yield break;
		foreach ( var file in Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories ) )
		{
			if ( !IsSource( file ) && !ShaderFormat.IsSlangCompiledPath( file ) ) continue;
			yield return (file, Path.GetRelativePath( folder, file ).Replace( '\\', '/' ));
		}
	}
}
