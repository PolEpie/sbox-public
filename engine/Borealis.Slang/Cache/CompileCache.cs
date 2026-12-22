using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Borealis.Slang;

/// <summary>
/// Compiled shaders: a source's offline compile (<see cref="SlangOutput"/>) first, then the disk cache, one file per source
/// file (<see cref="ShaderCacheFile"/>). An entry is found by a key of the compiler's identity, the tier and the source's file name and
/// text, and is used only while every file the compile read still has the contents it had then; anything else compiles
/// again and replaces it. Keys and the files read are relative (<see cref="DependencyPaths"/>), so the build's offline compile
/// serves any install.
/// </summary>
internal static class CompileCache
{
	/// <summary>Raised with any change to how an entry is keyed.</summary>
	const int Format = 3;

	static readonly Dictionary<string, string> identities = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Use the compiler version and Slang build tag so offline entries work across platforms and
	/// assembly rebuilds that produce the same shaders.
	/// </summary>
	public static string Identity( string slangDirectory )
	{
		lock ( identities )
		{
			if ( identities.TryGetValue( slangDirectory, out var known ) ) return known;
			return identities[slangDirectory] = $"{SlangCompiler.Version}:slang {Native.SlangApi.BuildTag( slangDirectory ) ?? "none"}";
		}
	}

	internal static string Hash( string text ) => Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( text ) ) );

	/// <summary>
	/// An entry's key: the compiler, the tier (with <see cref="ShaderDeclaration.CacheSalt(string)"/> for a text read differently
	/// before; <paramref name="salt"/> when it's known already), the file's name and its text; whether it's the layout entry.
	/// </summary>
	public static string Key( string slangDirectory, ShaderTier tier, string path, string text, bool layout, string salt = null ) =>
		KeyForIdentity( Identity( slangDirectory ), tier, path, text, layout, salt );

	internal static string KeyForIdentity( string identity, ShaderTier tier, string path, string text, bool layout, string salt = null ) =>
		Hash( $"{Format}|{identity}|{tier}{salt ?? ShaderDeclaration.CacheSalt( text )}|{Path.GetFileName( path ).ToLowerInvariant()}|{layout}|{text}" );

	/// <summary>The file an entry for <paramref name="path"/> lives in, and the prefix every entry for that file shares.</summary>
	static (string File, string Prefix) Place( string folder, string path, string key, bool layout )
	{
		var prefix = $"{Path.GetFileNameWithoutExtension( path )}.{(layout ? "layout." : "")}{Hash( Path.GetFullPath( path ).ToLowerInvariant() )[..8].ToLowerInvariant()}.";
		return (Path.Combine( folder, prefix + key[..16].ToLowerInvariant() + ".bin" ), prefix);
	}

	/// <summary>
	/// The compiled <paramref name="path"/> from its offline compile (<paramref name="offline"/>), else from <paramref name="folder"/>,
	/// or null. With <paramref name="layout"/>, its small entry of the name and material layout alone (no passes), which every
	/// compile writes too. <paramref name="declaration"/> is the text read already, when it is. An entry written before
	/// compiles kept their hooks takes them from the text's declaration, every hook, so a compile made from it (an offline
	/// compile from an older cache) keeps them whole.
	/// </summary>
	public static CompiledShader Load( string folder, IReadOnlyList<SlangOutput> offline, DependencyPaths paths, string slangDirectory, ShaderTier tier, string path, string text, bool layout = false, ShaderDeclaration declaration = null, string salt = null )
	{
		var key = Key( slangDirectory, tier, path, text, layout, salt ?? (declaration is null ? null : ShaderDeclaration.CacheSalt( declaration )) );
		CompiledShader Read( ReadOnlyMemory<byte> bytes, bool fromOffline ) => ShaderCacheFile.TryRead( bytes, fromOffline ? "" : key, paths.Resolve, ( r, dependencies ) => ShaderBinary.ReadShader( r, path, dependencies, fromOffline, SlangCompiler.InstanceHooks ), out var shader ) ? shader : null;

		foreach ( var output in offline )
		{
			if ( output.TryGet( key, out var bytes ) && Read( bytes, true ) is { } compiled ) return compiled;
		}

		if ( folder is not null )
		{
			var (file, _) = Place( folder, path, key, layout );
			try
			{
				if ( File.Exists( file ) && Read( File.ReadAllBytes( file ), false ) is { } cached ) return cached;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
			}
		}

		return null;
	}

	/// <summary>
	/// An entry for <paramref name="shader"/>, compiled from <paramref name="text"/>: its key, bytes and the files it read as
	/// named there, or null when it read a file <paramref name="paths"/> can't name.
	/// </summary>
	public static (string Key, byte[] Bytes, List<(string Name, string Hash)> Dependencies)? Entry( DependencyPaths paths, string slangDirectory, string path, string text, CompiledShader shader, bool layout, string salt = null )
	{
		var dependencies = new List<(string, string)>();
		foreach ( var dependency in shader.Dependencies )
		{
			if ( paths.Name( dependency ) is not { } name ) return null;
			dependencies.Add( (name, PassCache.FileHash( dependency )) );
		}

		var key = Key( slangDirectory, shader.Tier, path, text, layout, salt );
		var saved = layout ? new CompiledShader { Name = shader.Name, Tier = shader.Tier, Material = shader.Material, Passes = new Dictionary<string, CompiledPass>() } : shader;
		return (key, ShaderCacheFile.Write( key, dependencies, w => ShaderBinary.WriteShader( w, saved ) ), dependencies);
	}

	/// <summary>
	/// Keep <paramref name="shader"/>, compiled from <paramref name="text"/>, replacing older entries for its file, and its
	/// layout entry (<see cref="Load"/>); with <paramref name="layout"/>, only that. <paramref name="saved"/> is told of each.
	/// </summary>
	public static void Save( string folder, DependencyPaths paths, string slangDirectory, string path, string text, CompiledShader shader, bool layout = false, Action<string, byte[], List<(string Name, string Hash)>> saved = null, string salt = null )
	{
		salt ??= ShaderDeclaration.CacheSalt( text );
		if ( !layout ) Save( folder, paths, slangDirectory, path, text, shader, true, saved, salt );
		if ( Entry( paths, slangDirectory, path, text, shader, layout, salt ) is not var (key, bytes, dependencies) ) return;
		saved?.Invoke( key, bytes, dependencies );
		if ( folder is null ) return;

		var (file, prefix) = Place( folder, path, key, layout );
		ShaderCacheFile.Save( file, bytes );
		try
		{
			foreach ( var old in Directory.GetFiles( folder, prefix + "*.bin" ) )
			{
				if ( !string.Equals( old, file, StringComparison.OrdinalIgnoreCase ) ) File.Delete( old );
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
		}
	}
}

/// <summary>
/// The files a compile read, named in a cache entry relative to where the compiler finds them: <c>&lt;0&gt;/sbox/surface.slang</c>
/// under its first search path, <c>&lt;m&gt;/rock.shader</c> beside the module, and for a module written out of a compiled
/// file (<see cref="SlangOutput.SourceOf"/>) <c>&lt;p&gt;/shaders/tint.slangh</c> under the folder its package's files were written
/// to. A file elsewhere has no name, and its entry isn't kept.
/// </summary>
/// <remarks>
/// Search paths from <paramref name="engineFolders"/> on are the open projects' and change place with which project is open. Files
/// there are named <c>&lt;r&gt;/shaders/tint.slangh</c> under the module's own <paramref name="contentRoot"/>, or
/// <c>&lt;c&gt;/tint.slangh</c> for the first content folder that has one, so opening another project doesn't make entries stale.
/// </remarks>
internal sealed class DependencyPaths( IReadOnlyList<string> searchPaths, string moduleDirectory, string packageRoot = null, string contentRoot = null, int engineFolders = int.MaxValue )
{
	public string Name( string path )
	{
		var full = Path.GetFullPath( path );
		for ( int i = 0; i < searchPaths.Count; i++ )
		{
			if ( i >= engineFolders && Under( full, contentRoot ) is { } own ) return $"<r>/{own}";
			if ( Under( full, searchPaths[i] ) is not { } relative ) continue;
			// Another content folder's file of the same path hides this one: only its place tells them apart
			var hidden = i < engineFolders || !string.Equals( InContent( relative ), Path.Combine( searchPaths[i], relative ), StringComparison.OrdinalIgnoreCase );
			return hidden ? $"<{i}>/{relative}" : $"<c>/{relative}";
		}

		if ( Under( full, moduleDirectory ) is { } local ) return $"<m>/{local}";
		return Under( full, packageRoot ) is { } packaged ? $"<p>/{packaged}" : null;
	}

	public string Resolve( string name )
	{
		if ( name.StartsWith( "<m>/", StringComparison.Ordinal ) ) return Path.Combine( moduleDirectory, name[4..] );
		if ( name.StartsWith( "<p>/", StringComparison.Ordinal ) ) return packageRoot is null ? null : Path.Combine( packageRoot, name[4..] );
		if ( name.StartsWith( "<r>/", StringComparison.Ordinal ) ) return contentRoot is null ? null : Path.Combine( contentRoot, name[4..] );
		if ( name.StartsWith( "<c>/", StringComparison.Ordinal ) ) return InContent( name[4..] );
		var end = name.IndexOf( ">/", StringComparison.Ordinal );
		if ( !name.StartsWith( '<' ) || end < 0 || !int.TryParse( name.AsSpan( 1, end - 1 ), out var index ) || index >= searchPaths.Count ) return null;
		return Path.Combine( searchPaths[index], name[(end + 2)..] );
	}

	/// <summary>The file at <paramref name="relative"/> in the first content folder that has it, as an include finds it, or null.</summary>
	string InContent( string relative )
	{
		for ( int i = engineFolders; i < searchPaths.Count; i++ )
		{
			var file = Path.Combine( searchPaths[i], relative );
			if ( File.Exists( file ) ) return file;
		}

		return null;
	}

	/// <summary>The path of <paramref name="full"/> under <paramref name="folder"/>, with forward slashes, or null when it isn't under it.</summary>
	internal static string Under( string full, string folder )
	{
		if ( string.IsNullOrEmpty( folder ) ) return null;
		var root = Path.GetFullPath( folder ).TrimEnd( '\\', '/' ) + Path.DirectorySeparatorChar;
		return full.StartsWith( root, StringComparison.OrdinalIgnoreCase ) ? full[root.Length..].Replace( '\\', '/' ) : null;
	}
}
