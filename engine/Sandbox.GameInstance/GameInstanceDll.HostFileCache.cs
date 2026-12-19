using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using FileSystemEntry = System.IO.Enumeration.FileSystemEntry;
using Aggregate = Zio.FileSystems.AggregateFileSystem;
using SubSystem = Zio.FileSystems.SubFileSystem;

namespace Sandbox;

internal partial class GameInstanceDll
{
	// Never retain a Play's file systems or string tables. Only the last batch of disk files is reusable.
	internal sealed class HostFileCache
	{
		readonly record struct Entry( string Path, DateTime Written, PreparedNetworkFile File )
		{
			public long Size => File.Large?.Size ?? File.Contents.LongLength;
		}
		readonly ConcurrentDictionary<string, Entry> files = new( StringComparer.OrdinalIgnoreCase );

		// Watchers also catch replacements with preserved size and timestamps.
		internal void Invalidate( string name ) => files.TryRemove( name.TrimStart( '/' ), out _ );

		internal PreparedNetworkFile Read( Stream stream, string name, bool large )
		{
			if ( stream is not FileStream disk ) return Prepare( stream, name, large );

			// Open through the current mount graph first: a redirect or higher-priority mount can
			// change the actual download without changing anything in the project directory.
			var time = File.GetLastWriteTimeUtc( disk.SafeFileHandle );
			if ( files.TryGetValue( name, out var cached ) && cached.Path == disk.Name && cached.Written == time
				&& cached.File.Large.HasValue == large && cached.Size == disk.Length )
				return cached.File with { Name = name };

			var file = Prepare( stream, name, large );
			files[name] = new( disk.Name, time, file );
			return file;
		}

		// Files that are no longer published must not keep their contents in memory.
		internal void Trim( string[] names )
		{
			if ( files.IsEmpty ) return;
			var current = new HashSet<string>( names, files.Comparer );
			foreach ( var pair in files )
				if ( !current.Contains( pair.Key ) ) files.TryRemove( pair.Key, out _ );
		}

		internal sealed class Listing( HostFileCache cache, BaseFileSystem source, BaseFileSystem mounted, List<string> names, HashSet<string> hits )
		{
			internal List<string> Names => names;

			internal PreparedNetworkFile Read( string name )
			{
				if ( hits is not null && hits.Contains( name ) && cache.files.TryGetValue( name, out var cached ) )
					return cached.File;

				return ReadNetworkFile( source, mounted, name, cache, listed: true );
			}
		}

		// Windows returns size and write time with every directory entry. Reuse those under the
		// mount lock rather than resolving and reopening each unchanged file through every mount.
		// shortcut: NTFS refreshes an entry only when the writer closes the file, and only for the name it was
		// opened by, so a hard link changed through its other name stays a hit; open those if projects link content.
		internal Listing ListFiles( BaseFileSystem source, BaseFileSystem mounted )
		{
			Listing Normal() => new( this, source, mounted, source.FindFiles( "/", "*", true ), null );
			if ( !OperatingSystem.IsWindows() || source is not AggregateFileSystem game || mounted is not AggregateFileSystem all
				|| game.GetMounts() is not [Aggregate { Fallback: null } package] ) return Normal();

			var roots = package.GetFileSystems();
			if ( roots.Any( root => root is not (LocalSubFileSystem or SubSystem { Fallback: LocalSubFileSystem }) ) ) return Normal();
			var mounts = all.GetMounts();
			int index = mounts.IndexOf( package );
			if ( index < 0 ) return Normal();

			var names = new HashSet<string>( StringComparer.Ordinal );
			var hits = new HashSet<string>( StringComparer.Ordinal );
			// Names a higher-priority mount or root already serves. Only the first owner of a name can be a hit.
			var shadowed = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			try
			{
				// A later mount can replace a download without changing the project's copy.
				if ( !files.IsEmpty )
				{
					for ( int i = index + 1; i < mounts.Count; i++ )
						if ( !CollectOverrides( mounts[i] ) ) return Normal();
				}

				for ( int i = roots.Count - 1; i >= 0; i-- )
				{
					var root = roots[i].ConvertPathToInternal( Zio.UPath.Root );
					if ( !Directory.Exists( root ) ) continue;
					foreach ( var name in LocalSubFileSystem.EnumerateFiles<string>( root, Visit ) )
						names.Add( name );
				}
			}
			catch ( DirectoryNotFoundException )
			{
				return Normal();
			}

			// Zio merges aggregate paths in ordinal order, independent of mount order.
			var sorted = names.ToList();
			sorted.Sort( StringComparer.Ordinal );
			return new( this, source, mounted, sorted, hits );

			bool CollectOverrides( Zio.IFileSystem mount )
			{
				if ( mount is Aggregate { Fallback: null } group )
					return group.GetFileSystems().TrueForAll( CollectOverrides );

				if ( mount is Internal.RedirectFileSystem redirects )
				{
					foreach ( var pair in redirects.Files ) shadowed.Add( pair.Key.FullName[1..] );
					return true;
				}

				if ( mount is not (LocalSubFileSystem or SubSystem { Fallback: LocalSubFileSystem }) ) return false;
				if ( !mount.DirectoryExists( Zio.UPath.Root ) ) return true;
				foreach ( var path in mount.EnumeratePaths( Zio.UPath.Root, "*", SearchOption.AllDirectories, Zio.SearchTarget.File ) )
					shadowed.Add( path.FullName[1..] );
				return true;
			}

			string Visit( ref FileSystemEntry entry )
			{
				var name = LocalSubFileSystem.RelativePath( "", ref entry );
				if ( shadowed.Add( name ) && files.TryGetValue( name, out var cached ) && cached.File.Name == name
					&& (entry.Attributes & FileAttributes.ReparsePoint) == 0 && cached.Size == entry.Length
					&& cached.Written == entry.LastWriteTimeUtc.UtcDateTime && cached.Path == entry.ToFullPath() )
					hits.Add( name );
				return name;
			}
		}
	}

	static class EditorHostFiles
	{
		internal static readonly HostFileCache Content = new();
		internal static readonly HostFileCache Transient = new();

		static EditorHostFiles()
		{
			BaseFileSystem.FileWritten += Content.Invalidate;
			BaseFileSystem.FileWritten += Transient.Invalidate;
		}
	}
}
