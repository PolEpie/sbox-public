namespace Sandbox;

public partial class Terrain
{
	[ConVar( "r_terrain_control_stream", Min = 0, Max = 2, Help = "Stream a big terrain's control map as tiles around the camera instead of keeping it all on the GPU (0: off, 1: in game only, 2: always, editing the control map then doesn't work)" )]
	internal static int ControlStreamMode { get; set; } = 1;

	[ConVar( "r_terrain_control_stream_radius", Min = 1000, Help = "World units around the camera whose control map tiles stay resident" )]
	internal static float ControlStreamRadius { get; set; } = 80000;

	[ConVar( "r_terrain_control_stream_uploads", Min = 1, Max = 256, Help = "Most control map tiles uploaded per frame" )]
	internal static int ControlStreamUploads { get; set; } = 4;

	[ConVar( "r_terrain_control_stats", Help = "Log the terrain's control map memory once a second" )]
	internal static bool ControlStats { get; set; }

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
		ControlTileBuffer?.Dispose();

		_controlTiles = null;
		_controlTable = null;
		_controlOverview = null;
		_tileScratch = null;
		ControlTileBuffer = null;
		_residentTiles = 0;
	}

	uint[] BuildControlOverview()
	{
		int res = Storage.Resolution;
		int d = ControlOverviewDecimation;
		int n = res / d;

		var source = Storage.ControlMap;
		var overview = new uint[n * n];
		for ( int y = 0; y < n; y++ )
		{
			int row = (y * d + d / 2) * res + d / 2;
			for ( int x = 0; x < n; x++ )
				overview[y * n + x] = source[row + x * d];
		}

		return overview;
	}

	internal static int ControlTilesPerSide( int res ) => (res + ControlTileSize - 1) / ControlTileSize;

	/// <summary>
	/// Copies a tile and its one texel border out of a control map of res² texels into destination, (tile size + 2)² texels.
	/// Past the terrain's edge the border repeats the edge, as clamping the single texture did.
	/// </summary>
	internal static void ReadControlTile( uint[] source, int res, int tile, uint[] destination )
	{
		int side = ControlTileSize + 2;
		int tilesPerSide = ControlTilesPerSide( res );
		int x0 = tile % tilesPerSide * ControlTileSize - 1;
		int y0 = tile / tilesPerSide * ControlTileSize - 1;

		for ( int y = 0; y < side; y++ )
		{
			int row = Math.Clamp( y0 + y, 0, res - 1 ) * res;
			int dest = y * side;

			destination[dest] = source[row + Math.Max( x0, 0 )];

			// The tile's own texels, fewer in the last one
			int own = Math.Min( ControlTileSize, res - (x0 + 1) );
			source.AsSpan( row + x0 + 1, own ).CopyTo( destination.AsSpan( dest + 1, own ) );

			// The right border: the next tile's first texel, or the edge repeated
			for ( int x = 1 + own; x < side; x++ )
				destination[dest + x] = source[row + Math.Min( x0 + x, res - 1 )];
		}
	}

	ReadOnlySpan<uint> ReadControlTile( int tile )
	{
		_tileScratch ??= new uint[(ControlTileSize + 2) * (ControlTileSize + 2)];
		ReadControlTile( Storage.ControlMap, Storage.Resolution, tile, _tileScratch );
		return _tileScratch;
	}

	void LoadControlTile( int tile )
	{
		int side = ControlTileSize + 2;
		var texture = Texture.Create( side, side, ImageFormat.R32_UINT )
			.WithData( ReadControlTile( tile ) )
			.WithName( "terrain_control_tile" )
			.Finish();

		_controlTiles[tile] = texture;
		_controlTable[tile] = (uint)texture.Index;
		_residentTiles++;
		_controlTableDirty = true;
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
			float left = tile % _tilesPerSide * tileWorld;
			float top = tile / _tilesPerSide * tileWorld;
			float dx = Math.Max( Math.Max( left - local.x, local.x - (left + tileWorld) ), 0 );
			float dy = Math.Max( Math.Max( top - local.y, local.y - (top + tileWorld) ), 0 );
			float distance = MathF.Sqrt( dx * dx + dy * dy );

			if ( _controlTiles[tile] is null )
			{
				if ( distance <= radius )
					_tileQueue.Add( (distance, tile) );
			}
			else if ( distance > evictRadius )
			{
				EvictControlTile( tile );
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

	/// <summary>
	/// The control map changed on the CPU: rebuild the overview and send every resident tile again.
	/// </summary>
	void RefreshControlStream()
	{
		_controlOverview.Update( new ReadOnlySpan<uint>( BuildControlOverview() ) );

		for ( int tile = 0; tile < _controlTiles.Length; tile++ )
			_controlTiles[tile]?.Update( ReadControlTile( tile ) );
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
		double cpuArray = Storage.ControlMap.Length * 4L / Mb;
		double heightGpu = GpuBytes( HeightMap ) / Mb;

		if ( ControlStreamed )
		{
			double gpu = (tiles + GpuBytes( _controlOverview )) / Mb;
			double updateMs = _controlStreamFrames > 0 ? _controlStreamTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _controlStreamFrames : 0;
			_controlStreamTicks = 0;
			_controlStreamFrames = 0;
			Log.Info( $"[terrain control] streamed {resolution}²: {_residentTiles}/{_controlTiles.Length} tiles, gpu {gpu:0.0} MB (one texture {oneTexture:0.0} MB), cpu array {cpuArray:0.0} MB, heightmap gpu {heightGpu:0.0} MB, gc heap {GC.GetTotalMemory( false ) / Mb:0} MB, working set {Environment.WorkingSet / Mb:0} MB, stream update {updateMs:0.000} ms/frame" );
		}
		else
		{
			Log.Info( $"[terrain control] one texture {resolution}²: gpu {GpuBytes( ControlMap ) / Mb:0.0} MB, cpu array {cpuArray:0.0} MB, heightmap gpu {heightGpu:0.0} MB, gc heap {GC.GetTotalMemory( false ) / Mb:0} MB, working set {Environment.WorkingSet / Mb:0} MB" );
		}
	}
}
