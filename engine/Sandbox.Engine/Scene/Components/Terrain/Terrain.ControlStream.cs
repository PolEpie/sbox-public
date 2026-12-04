namespace Sandbox;

public partial class Terrain
{
	[ConVar( "r_terrain_control_stream", Min = 0, Max = 2, Help = "Stream a big terrain's control map as tiles around the camera instead of keeping it all on the GPU (0: off, 1: in game only, 2: always: the editor paints it on the CPU, tile by tile)" )]
	internal static int ControlStreamMode { get; set; } = 1;

	[ConVar( "r_terrain_control_stream_radius", Min = 1000, Help = "World units around the camera whose control map tiles stay resident" )]
	internal static float ControlStreamRadius { get; set; } = 80000;

	[ConVar( "r_terrain_control_stream_uploads", Min = 1, Max = 256, Help = "Most control map tiles uploaded per frame" )]
	internal static int ControlStreamUploads { get; set; } = 4;

	[ConVar( "r_terrain_control_stats", Help = "Log the terrain's control map memory once a second" )]
	internal static bool ControlStats { get; set; }

	[ConVar( "r_terrain_control_debug", Help = "Draw the streamed control map's tiles on screen: green resident, yellow waiting to load, dark grey out of range, white the camera's tile" )]
	internal static bool ControlDebug { get; set; }

	TerrainControlDebugSceneObject _debugTiles;
	int _controlEvictions;
	long _controlTileLoadsTotal;
	double _debugGpuMb;
	RealTimeSince _debugGpuAge;

	/// <summary>
	/// Texels per tile side, not counting the one texel border each tile keeps from its neighbours so a bilinear
	/// gather never leaves its tile. 254 makes the texture 256², which the allocator takes whole: a 258² one measured
	/// half again its size. A terrain's last tile is partial when its resolution isn't a multiple of this.
	/// </summary>
	internal const int ControlTileSize = 254;

	/// <summary>
	/// The overview is one texel per this many control map texels per side. It's always resident and stands in for
	/// tiles that aren't.
	/// </summary>
	internal const int ControlOverviewDecimation = 16;

	// Under this a control map is small enough to not bother
	const int MinStreamedResolution = 2048;

	int _tilesPerSide;
	Texture[] _controlTiles;
	uint[] _controlTable;
	Texture _controlOverview;
	uint[] _tileScratch;
	int _residentTiles;
	bool _controlTableDirty;
	readonly List<(float Distance, int Tile)> _tileQueue = [];
	RealTimeSince _controlStatsAge;

	GpuBuffer<uint> ControlTileBuffer;

	/// <summary>
	/// The control map lives in tiles that stream in around the camera, not in one texture, so editing it on the GPU isn't possible.
	/// </summary>
	public bool IsControlMapStreamed => ControlStreamed;

	bool ControlStreamed => _controlOverview is not null;

	long _controlStreamTicks;
	int _controlStreamFrames;
	long _controlTileLoadTicks;
	int _controlTileLoads;

	bool ShouldStreamControlMap()
	{
		if ( Storage is not { Resolution: >= MinStreamedResolution } ) return false;

		return ControlStreamMode switch
		{
			0 => false,
			2 => true,
			_ => !Scene.IsEditor,
		};
	}

	void CreateControlStream()
	{
		_tilesPerSide = ControlTilesPerSide( Storage.Resolution );
		_controlTiles = new Texture[_tilesPerSide * _tilesPerSide];
		_controlTable = new uint[_controlTiles.Length];
		_residentTiles = 0;

		ControlTileBuffer = new( _controlTable.Length );
		_controlTableDirty = true;

		var overview = BuildControlOverview();
		_controlOverview = Texture.Create( Storage.Resolution / ControlOverviewDecimation, Storage.Resolution / ControlOverviewDecimation, ImageFormat.R32_UINT )
			.WithData( new ReadOnlySpan<uint>( overview ) )
			.WithName( "terrain_control_overview" )
			.Finish();
	}

	void DisposeControlStream()
	{
		if ( _controlTiles is not null )
		{
			foreach ( var tile in _controlTiles )
				tile?.Dispose();
		}

		_controlOverview?.Dispose();
		_debugTiles?.Delete();
		ControlTileBuffer?.Dispose();

		_controlTiles = null;
		_controlTable = null;
		_controlOverview = null;
		_debugTiles = null;
		_controlEvictions = 0;
		_controlTileLoadsTotal = 0;
		_tileScratch = null;
		ControlTileBuffer = null;
		_residentTiles = 0;
	}

	uint[] BuildControlOverview() => Storage.GetControlOverview( ControlOverviewDecimation );

	internal static int ControlTilesPerSide( int res ) => (res + ControlTileSize - 1) / ControlTileSize;

	/// <summary>
	/// Reads a tile and its one texel border out of the storage's control map into destination, (tile size + 2)² texels.
	/// Past the terrain's edge the border repeats the edge, as clamping the single texture did.
	/// </summary>
	internal static void ReadControlTile( TerrainStorage storage, int tile, uint[] destination )
	{
		int res = storage.Resolution;
		int side = ControlTileSize + 2;
		int tilesPerSide = ControlTilesPerSide( res );
		int x0 = tile % tilesPerSide * ControlTileSize - 1;
		int y0 = tile / tilesPerSide * ControlTileSize - 1;

		// The part of the window inside the terrain is read, and the border outside it copied from the edge
		int left = Math.Max( x0, 0 ), right = Math.Min( x0 + side, res );
		int top = Math.Max( y0, 0 ), bottom = Math.Min( y0 + side, res );
		int dx = left - x0, dy = top - y0, width = right - left, height = bottom - top;

		storage.ReadControlRegion( left, top, width, height, destination, dy * side + dx, side );

		for ( int y = dy; y < dy + height; y++ )
		{
			int row = y * side;
			for ( int x = 0; x < dx; x++ )
				destination[row + x] = destination[row + dx];
			for ( int x = dx + width; x < side; x++ )
				destination[row + x] = destination[row + dx + width - 1];
		}

		for ( int y = 0; y < dy; y++ )
			Array.Copy( destination, dy * side, destination, y * side, side );
		for ( int y = dy + height; y < side; y++ )
			Array.Copy( destination, (dy + height - 1) * side, destination, y * side, side );
	}

	ReadOnlySpan<uint> ReadControlTile( int tile )
	{
		_tileScratch ??= new uint[(ControlTileSize + 2) * (ControlTileSize + 2)];
		ReadControlTile( Storage, tile, _tileScratch );
		return _tileScratch;
	}

	void LoadControlTile( int tile )
	{
		long start = System.Diagnostics.Stopwatch.GetTimestamp();

		int side = ControlTileSize + 2;
		var texture = Texture.Create( side, side, ImageFormat.R32_UINT )
			.WithData( ReadControlTile( tile ) )
			.WithName( "terrain_control_tile" )
			.Finish();

		_controlTiles[tile] = texture;
		_controlTable[tile] = (uint)texture.Index;
		_residentTiles++;
		_controlTableDirty = true;

		_controlTileLoads++;
		_controlTileLoadsTotal++;
		_controlTileLoadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
	}

	void EvictControlTile( int tile )
	{
		_controlTiles[tile].Dispose();
		_controlTiles[tile] = null;
		_controlTable[tile] = 0;
		_residentTiles--;
		_controlTableDirty = true;
	}

	/// <summary>
	/// Keeps the tiles near the camera resident, closest first and a few a frame, and lets go of the ones that fell behind.
	/// </summary>
	void UpdateControlStream( Vector3 cameraPosition )
	{
		var local = WorldTransform.PointToLocal( cameraPosition );
		float tileWorld = ControlTileSize * UnitsPerTexel;
		float radius = ControlStreamRadius;
		float evictRadius = radius * 1.15f + tileWorld;

		_tileQueue.Clear();

		for ( int tile = 0; tile < _controlTiles.Length; tile++ )
		{
			float distance = ControlTileDistance( tile, local, tileWorld );
			if ( _controlTiles[tile] is null )
			{
				if ( distance <= radius )
					_tileQueue.Add( (distance, tile) );
			}
			else if ( distance > evictRadius )
			{
				EvictControlTile( tile );
				_controlEvictions++;
			}
		}

		if ( _tileQueue.Count > 0 )
		{
			_tileQueue.Sort( ( a, b ) => a.Distance.CompareTo( b.Distance ) );

			int budget = Math.Min( ControlStreamUploads, _tileQueue.Count );
			for ( int i = 0; i < budget; i++ )
				LoadControlTile( _tileQueue[i].Tile );
		}

		if ( _controlTableDirty )
		{
			_controlTableDirty = false;
			ControlTileBuffer.SetData( _controlTable );
		}
	}

	/// <summary>Distance from a terrain-local position to the nearest point of a control tile, in world units.</summary>
	float ControlTileDistance( int tile, Vector3 local, float tileWorld )
	{
		float left = tile % _tilesPerSide * tileWorld;
		float top = tile / _tilesPerSide * tileWorld;
		float dx = Math.Max( Math.Max( left - local.x, local.x - (left + tileWorld) ), 0 );
		float dy = Math.Max( Math.Max( top - local.y, local.y - (top + tileWorld) ), 0 );
		return MathF.Sqrt( dx * dx + dy * dy );
	}

	/// <summary>
	/// Draws the tile grid as a small map in the screen's top left (r_terrain_control_debug): green is resident, yellow in range and
	/// waiting to load, dark grey out of range, the white texel is the camera's tile. Row 0 is the terrain's local y = 0.
	/// </summary>
	void DrawControlDebug( Vector3 cameraPosition )
	{
		int n = _tilesPerSide;
		var local = WorldTransform.PointToLocal( cameraPosition );
		float tileWorld = ControlTileSize * UnitsPerTexel;
		float radius = ControlStreamRadius;

		var pixels = new Color[n * n];
		int waiting = 0;

		for ( int tile = 0; tile < pixels.Length; tile++ )
		{
			if ( _controlTiles[tile] is not null ) pixels[tile] = new Color32( 60, 200, 80, 255 );
			else if ( ControlTileDistance( tile, local, tileWorld ) <= radius ) { pixels[tile] = new Color32( 240, 200, 40, 255 ); waiting++; }
			else pixels[tile] = new Color32( 40, 40, 46, 255 );
		}

		int camX = Math.Clamp( (int)MathF.Floor( local.x / tileWorld ), 0, n - 1 );
		int camY = Math.Clamp( (int)MathF.Floor( local.y / tileWorld ), 0, n - 1 );
		pixels[camY * n + camX] = Color.White;

		// A whole number of screen pixels per tile keeps the tiles crisp
		int scale = Math.Max( 1, Math.Min( 8, 280 / n ) );
		var origin = new Vector2( 12, 48 );

		_debugTiles ??= new TerrainControlDebugSceneObject( Scene.SceneWorld );
		_debugTiles.Set( new Rect( origin.x, origin.y, n * scale, n * scale ), n, pixels );

		var overlay = Scene.DebugOverlay;

		// Asking the device for every tile's size is too much to do every frame
		if ( _debugGpuAge > 1 )
		{
			_debugGpuAge = 0;
			double bytes = GpuBytes( _controlOverview );
			foreach ( var tile in _controlTiles ) bytes += GpuBytes( tile );
			_debugGpuMb = bytes / (1024.0 * 1024.0);
		}

		overlay.ScreenText( origin + new Vector2( 0, n * scale + 6 ),
			$"terrain control {Storage.Resolution}²: {_residentTiles}/{_controlTiles.Length} tiles resident, {waiting} waiting, {_controlTileLoadsTotal} loaded, {_controlEvictions} evicted, gpu {_debugGpuMb:0.0} MB\n" +
			$"camera tile ({camX}, {camY}), radius {radius:0} units ({radius / tileWorld:0.0} tiles), {ControlStreamUploads} loads per frame",
			12, TextFlag.LeftTop, Color.White );
	}

	/// <summary>
	/// The control map changed on the CPU: rebuild the overview and send every resident tile again.
	/// </summary>
	void RefreshControlStream()
	{
		_controlOverview.Update( new ReadOnlySpan<uint>( BuildControlOverview() ) );

		for ( int tile = 0; tile < _controlTiles.Length; tile++ )
			_controlTiles[tile]?.Update( ReadControlTile( tile ) );
	}

	/// <summary>
	/// A rectangle of the control map changed on the CPU: send the overview and the resident tiles whose window (the tile and its
	/// one texel border) touches it.
	/// </summary>
	void RefreshControlStreamRegion( RectInt region )
	{
		_controlOverview.Update( new ReadOnlySpan<uint>( BuildControlOverview() ) );

		const int t = ControlTileSize;
		int firstX = region.Left - t - 1 < 0 ? 0 : (region.Left - t - 1) / t + 1;
		int firstY = region.Top - t - 1 < 0 ? 0 : (region.Top - t - 1) / t + 1;
		int lastX = Math.Min( _tilesPerSide - 1, region.Right / t );
		int lastY = Math.Min( _tilesPerSide - 1, region.Bottom / t );

		for ( int y = firstY; y <= lastY; y++ )
		{
			for ( int x = firstX; x <= lastX; x++ )
			{
				int tile = y * _tilesPerSide + x;
				_controlTiles[tile]?.Update( ReadControlTile( tile ) );
			}
		}
	}

	static long GpuBytes( Texture texture )
		=> texture is not null && RenderBackend.Default is BorealisVulkanRenderBackend gpu && gpu.ResidentTextureOf( texture ) is { } resident ? resident.Bytes : 0;

	/// <summary>
	/// What the control map costs now, against keeping all of it in one texture. The numbers are exact for the GPU
	/// (what the device allocated) and for the CPU array; the heap and working set are the process's.
	/// </summary>
	void LogControlStats()
	{
		const double Mb = 1024.0 * 1024.0;

		long tiles = 0;
		if ( _controlTiles is not null )
		{
			foreach ( var tile in _controlTiles )
				tiles += GpuBytes( tile );
		}

		long resolution = Storage.Resolution;
		double oneTexture = resolution * resolution * 4 / Mb;
		double cpuArray = Storage.ControlMapIsTiled ? 0 : resolution * resolution * 4L / Mb;
		double heightGpu = GpuBytes( HeightMap ) / Mb;
		double normalGpu = GpuBytes( NormalMap ) / Mb;

		if ( ControlStreamed )
		{
			double gpu = (tiles + GpuBytes( _controlOverview )) / Mb;
			double updateMs = _controlStreamFrames > 0 ? _controlStreamTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _controlStreamFrames : 0;
			_controlStreamTicks = 0;
			_controlStreamFrames = 0;
			double loadMs = _controlTileLoads > 0 ? _controlTileLoadTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _controlTileLoads : 0;
			Log.Info( $"[terrain control] streamed {resolution}²: {_residentTiles}/{_controlTiles.Length} tiles, gpu {gpu:0.0} MB (one texture {oneTexture:0.0} MB), cpu array {cpuArray:0.0} MB{(Storage.ControlMapIsTiled ? " (tiles only)" : "")}, heightmap gpu {heightGpu:0.0} MB, normal map gpu {normalGpu:0.0} MB, gc heap {GC.GetTotalMemory( false ) / Mb:0} MB, working set {Environment.WorkingSet / Mb:0} MB, stream update {updateMs:0.000} ms/frame, {_controlTileLoads} tile loads at {loadMs:0.00} ms" );
			_controlTileLoads = 0;
			_controlTileLoadTicks = 0;
		}
		else
		{
			Log.Info( $"[terrain control] one texture {resolution}²: gpu {GpuBytes( ControlMap ) / Mb:0.0} MB, cpu array {cpuArray:0.0} MB, heightmap gpu {heightGpu:0.0} MB, normal map gpu {normalGpu:0.0} MB, gc heap {GC.GetTotalMemory( false ) / Mb:0} MB, working set {Environment.WorkingSet / Mb:0} MB" );
		}
	}
}
