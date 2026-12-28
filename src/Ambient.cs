using System.Numerics;
using System.Text;

namespace MapPorter;

/// <summary>GMod's ambient light for models: vrad stores, per BSP leaf, a few ambient cubes (light arriving along
/// +X -X +Y -Y +Z -Z) that the engine blends to light props and players. This resamples them on a regular grid in
/// s&box's light probe volume layout, so moving and static props get the same light they get in GMod.</summary>
static class AmbientProbes
{
	/// <summary>Switched: the lights that can be turned off here and where the probes are for every combination of them,
	/// "style,style:offset,offset,offset,offset" (a bit per light, in that order; the last one is all of them on).</summary>
	public sealed record Block( Vector3 Mins, Vector3 Maxs, int N, int Offset, int Priority, string Switched = "" );

	/// <summary>The light of one or more big props, on a grid of its own.</summary>
	public sealed record PropGrid( Vector3 Mins, Vector3 Maxs, int N, Vector3[] Cube, int Priority );

	/// <summary>A cube of the map with a probe grid in it. Where that grid is too coarse, its eight halves replace it.</summary>
	sealed class Node( Vector3 mins, float spacing, int level, Node? parent )
	{
		public readonly Node? Parent = parent;
		/// <summary>The probes that were worked out themselves, not filled in from others.</summary>
		public bool[] Own = [];
		/// <summary>What each switchable light adds to Cube.</summary>
		public Dictionary<int, Vector3[]> Switched = [];
		public readonly Vector3 Mins = mins;
		public readonly float Spacing = spacing;
		public readonly int Level = level;
		public readonly Vector3[] Cube = new Vector3[Cells * 6];
		public int Open;
		/// <summary>The spots people stand at in this cube, and how far off the light is there, added up.</summary>
		public List<int> Spots = [];
		public float Error;
	}

	const int N = 8, Cells = N * N * N;
	// the finest grid: a probe every 32 units, half a player's height
	const float Finest = 32;
	// a room threshold's own volume: 8 probes across
	const int TN = 8;

	/// <summary>Writes the probe file (16-bit float RGBA, as the graphics card takes it) and returns the probe blocks: s&box face order +X +Y +Z -X -Y -Z stacked along
	/// z, x fastest. The grid starts coarse everywhere and is halved, worst first, where the light at the spots people stand at
	/// differs from what the engine would give there, until the budget (in probes) runs out.</summary>
	public static List<Block>? Write( LeafAmbient leafAmbient, ModelLighting? direct, BspWorld world, Vector3 mins, Vector3 maxs, string path, Action<string> log, int budget = 1_000_000,
		List<(Vector3 Mins, Vector3 Maxs)>? thresholds = null, List<PropGrid>? props = null, IReadOnlyDictionary<int, ModelLighting>? switches = null )
	{
		bool Sample( Vector3 p, Vector3[] cube, int at )
		{
			// a probe inside a func_detail wall has no light of its own, though its leaf is open
			if ( world.InSolid( p ) || !leafAmbient.Sample( p, cube, at ) ) return false;
			if ( cube.Length > 0 ) direct?.AddDirect( p, cube, at );
			return true;
		}

		// what the engine gives a player at each spot
		var spots = StandingSpots( world, mins, maxs );
		var truth = new Vector3[spots.Count * 6];
		var lit = new bool[spots.Count];
		Parallel.For( 0, spots.Count, i => lit[i] = Sample( spots[i], truth, i * 6 ) );

		Node? Make( Vector3 at, float spacing, IEnumerable<int> candidates, Node? parent )
		{
			var node = new Node( at, spacing, parent is null ? 0 : parent.Level + 1, parent );
			var size = spacing * N;
			foreach ( var i in candidates ) if ( Inside( spots[i], at, size ) ) node.Spots.Add( i );
			// a finer grid only works out the probes around where people go; the rest keep the coarser grid's light
			var wanted = new bool[Cells];
			if ( parent is null ) Array.Fill( wanted, true );
			foreach ( var i in parent is null ? [] : node.Spots )
			{
				var g = (spots[i] - at) / spacing;
				for ( var z = Math.Max( 0, (int)g.Z - 1 ); z <= Math.Min( N - 1, (int)g.Z + 1 ); z++ )
					for ( var y = Math.Max( 0, (int)g.Y - 1 ); y <= Math.Min( N - 1, (int)g.Y + 1 ); y++ )
						for ( var x = Math.Max( 0, (int)g.X - 1 ); x <= Math.Min( N - 1, (int)g.X + 1 ); x++ ) wanted[(z * N + y) * N + x] = true;
			}
			Vector3 Probe( int c ) => at + new Vector3( c % N + 0.5f, c / N % N + 0.5f, c / (N * N) + 0.5f ) * spacing;
			var filled = new bool[Cells];
			// each probe traces to the lights around it: spread over the cores
			Parallel.For( 0, Cells, c => { if ( wanted[c] ) filled[c] = Sample( Probe( c ), node.Cube, c * 6 ); } );
			node.Open = filled.Count( f => f );
			node.Own = (bool[])filled.Clone();
			if ( node.Open > 0 ) Dilate( node.Cube, filled, N, parent is null ? N * 2 : 2 );
			if ( parent is { Open: > 0 } )
				for ( var c = 0; c < Cells; c++ )
					for ( var f = 0; f < 6 && !filled[c]; f++ ) node.Cube[c * 6 + f] = At( parent.Cube, N, (Probe( c ) - parent.Mins) / (parent.Spacing * N), f );
			foreach ( var i in node.Spots ) node.Error += Difference( node.Cube, N, (spots[i] - at) / size, truth, i * 6 );
			// a cube without a probe in open space can still hold a small room: finer probes may land in it
			if ( node.Open == 0 && node.Spots.Count == 0 ) return null;
			return node;
		}

		// the coarse grid: cubes of 8192 units
		var top = Finest * 32;
		var nodes = new List<Node>();
		var all = Enumerable.Range( 0, spots.Count ).Where( i => lit[i] ).ToList();
		for ( var z = mins.Z; z < maxs.Z; z += top * N )
			for ( var y = mins.Y; y < maxs.Y; y += top * N )
				for ( var x = mins.X; x < maxs.X; x += top * N )
					if ( Make( new Vector3( x, y, z ), top, all, null ) is { } n ) nodes.Add( n );
		if ( nodes.Count == 0 ) { log( "  ambient light: no probe landed in open space, skipped" ); return null; }
		var before = nodes.Sum( n => n.Error );
		// cubes that were split stay underneath, for the few places none of their halves has a probe in
		var kept = nodes.ToList();
		var queue = new PriorityQueue<Node, float>();
		foreach ( var n in nodes ) queue.Enqueue( n, -n.Error );
		var used = nodes.Count * Cells;
		while ( queue.Count > 0 && used < budget )
		{
			var n = queue.Dequeue();
			// good enough: no visible difference on average
			if ( n.Spacing <= Finest || n.Error <= 0.002f * n.Spots.Count ) continue;
			var half = n.Spacing / 2;
			var parts = 0;
			for ( var k = 0; k < 8; k++ )
			{
				var at = n.Mins + new Vector3( k & 1, k >> 1 & 1, k >> 2 ) * (half * N);
				// only where people go: elsewhere the coarser grid does
				if ( !n.Spots.Any( i => Inside( spots[i], at, half * N ) ) || Make( at, half, n.Spots, n ) is not { } child ) continue;
				kept.Add( child );
				queue.Enqueue( child, -child.Error );
				used += Cells;
				parts++;
			}
		}

		var blocks = new List<Block>();
		// a threshold gets a volume of its own only when that puts the probes closer together than the grid there
		thresholds = (thresholds ?? []).Where( t =>
		{
			var step = (t.Maxs - t.Mins) / TN;
			var here = kept.Where( n => n.Open > 0 && Inside( (t.Mins + t.Maxs) / 2, n.Mins, n.Spacing * N ) ).MinBy( n => n.Spacing );
			return here is null || MathF.Max( step.X, MathF.Max( step.Y, step.Z ) ) < here.Spacing;
		} ).ToList();
		var bytes = new List<byte>( (kept.Count * Cells + thresholds.Count * TN * TN * TN) * 48 );
		// a switchable light's share, filled in the same way as the whole: parents come before their halves in `kept`
		foreach ( var n in kept.Where( n => n.Open > 0 ) )
			foreach ( var (style, lights) in switches ?? new Dictionary<int, ModelLighting>() )
			{
				var share = new Vector3[Cells * 6];
				Vector3 Probe( int c ) => n.Mins + new Vector3( c % N + 0.5f, c / N % N + 0.5f, c / (N * N) + 0.5f ) * n.Spacing;
				if ( lights.Reaches( n.Mins, n.Mins + new Vector3( n.Spacing * N ) ) ) Parallel.For( 0, Cells, c => { if ( n.Own[c] ) lights.AddDirect( Probe( c ), share, c * 6 ); } );
				var filled = (bool[])n.Own.Clone();
				Dilate( share, filled, N, n.Parent is null ? N * 2 : 2 );
				if ( n.Parent is { Open: > 0 } && n.Parent.Switched.TryGetValue( style, out var above ) )
					for ( var c = 0; c < Cells; c++ )
						for ( var f = 0; f < 6 && !filled[c]; f++ ) share[c * 6 + f] = At( above, N, (Probe( c ) - n.Parent.Mins) / (n.Parent.Spacing * N), f );
				if ( share.Any( v => v != Vector3.Zero ) ) n.Switched[style] = share;
			}
		foreach ( var n in kept ) if ( n.Open > 0 ) Add( n.Mins, n.Mins + new Vector3( n.Spacing * N ), N, n.Cube, 1 + n.Level, n.Switched );
		var coarse = blocks.Count;
		// room thresholds (doorways, airlocks): a fine volume each, so probes sit on both sides of the opening a few units apart
		var tcube = new Vector3[TN * TN * TN * 6];
		var tfilled = new bool[TN * TN * TN];
		foreach ( var (tmin, tmax) in thresholds )
		{
			var step = (tmax - tmin) / TN;
			Array.Clear( tfilled );
			Parallel.For( 0, tfilled.Length, c =>
			{
				if ( Sample( tmin + new Vector3( c % TN + 0.5f, c / TN % TN + 0.5f, c / (TN * TN) + 0.5f ) * step, tcube, c * 6 ) ) tfilled[c] = true;
			} );
			if ( !tfilled.Any( f => f ) ) continue;
			var shares = new Dictionary<int, Vector3[]>();
			foreach ( var (style, lights) in switches ?? new Dictionary<int, ModelLighting>() )
			{
				if ( !lights.Reaches( tmin, tmax ) ) continue;
				var share = new Vector3[tcube.Length];
				for ( var c = 0; c < tfilled.Length; c++ )
					if ( tfilled[c] ) lights.AddDirect( tmin + new Vector3( c % TN + 0.5f, c / TN % TN + 0.5f, c / (TN * TN) + 0.5f ) * step, share, c * 6 );
				Dilate( share, (bool[])tfilled.Clone(), TN, TN * 2 );
				if ( share.Any( v => v != Vector3.Zero ) ) shares[style] = share;
			}
			Dilate( tcube, tfilled, TN, TN * 2 );
			Add( tmin, tmax, TN, tcube, 9, shares );
		}
		var rooms = blocks.Count - coarse;
		foreach ( var g in props ?? [] ) Add( g.Mins, g.Maxs, g.N, g.Cube, g.Priority );
		File.WriteAllBytes( path, bytes.ToArray() );

		// how much of the walkable map the light is right in, before and after
		var best = new Node?[spots.Count];
		foreach ( var n in kept ) if ( n.Open > 0 ) foreach ( var i in n.Spots ) if ( best[i] is null || best[i]!.Level < n.Level ) best[i] = n;
		int dark = 0; var after = 0f;
		foreach ( var i in all )
		{
			if ( best[i] is not { } n ) { dark++; continue; }
			after += Difference( n.Cube, N, (spots[i] - n.Mins) / (n.Spacing * N), truth, i * 6 );
			if ( Dark( n.Cube, N, (spots[i] - n.Mins) / (n.Spacing * N), truth, i * 6 ) ) dark++;
		}
		log( $"  GMod ambient light ({(leafAmbient.Hdr ? "HDR" : "LDR")}): {coarse} probe volumes, a probe every {string.Join( ", ", kept.Where( n => n.Open > 0 ).GroupBy( n => n.Spacing ).OrderByDescending( g => g.Key ).Select( g => $"{g.Key:0} units x{g.Count()}" ) )}; {rooms} fine volumes at room thresholds" );
		if ( all.Count > 0 ) log( $"    checked at {all.Count:n0} spots people can stand at: {100f * dark / all.Count:0.0}% less than half as bright as in GMod, average difference {255 * after / all.Count:0.0} of 255 ({255 * before / all.Count:0.0} with the coarse grid)" );
		return blocks;

		void Add( Vector3 bmin, Vector3 bmax, int n, Vector3[] cube, int priority, Dictionary<int, Vector3[]>? switched = null )
		{
			// ready to use: a script takes tens of milliseconds to work out one volume, far too long while people play
			int Put( Func<int, Vector3> light )
			{
				var offset = bytes.Count;
				var block = new byte[n * n * n * 48];
				for ( var c = 0; c < n * n * n; c++ )
					for ( var f = 0; f < 6; f++ ) EncodeHalf( light( c * 6 + f ), block, (f * n * n * n + c) * 8 );
				bytes.AddRange( block );
				return offset;
			}
			// more lights than this on one volume, and the faintest stay on: every combination of them is stored
			var shares = (switched ?? []).OrderByDescending( s => s.Value.Sum( v => v.X + v.Y + v.Z ) ).Take( 5 ).OrderBy( s => s.Key ).ToList();
			var states = Enumerable.Range( 0, 1 << shares.Count ).Select( state => Put( i =>
			{
				var v = cube[i];
				for ( var s = 0; s < shares.Count; s++ ) if ( (state >> s & 1) == 0 ) v -= shares[s].Value[i];
				return Vector3.Max( Vector3.Zero, v );
			} ) ).ToList();
			blocks.Add( new Block( bmin, bmax, n, states[^1], priority, shares.Count == 0 ? "" : string.Join( ',', shares.Select( s => s.Key ) ) + ":" + string.Join( ',', states ) ) );
		}
	}

	static bool Inside( Vector3 p, Vector3 mins, float size ) =>
		p.X >= mins.X && p.Y >= mins.Y && p.Z >= mins.Z && p.X < mins.X + size && p.Y < mins.Y + size && p.Z < mins.Z + size;

	/// <summary>Where a player's body and eyes are, on a grid over the map's floors.</summary>
	public static List<Vector3> StandingSpots( BspWorld world, Vector3 mins, Vector3 maxs )
	{
		const int Most = 60_000;
		const int NotFloor = BspWorld.SURF_SKY | BspWorld.SURF_SKY2D | BspWorld.SURF_NODRAW | BspWorld.SURF_TRIGGER | BspWorld.SURF_HINT | BspWorld.SURF_SKIP;
		var floors = new List<List<Vector3>>();
		var area = 0f;
		if ( world.Models.Length == 0 ) return [];
		void Floor( List<Vector3> pts )
		{
			var cross = Cross( pts );
			if ( cross.Z <= 0.7f * cross.Length() ) return;
			floors.Add( pts );
			area += cross.Z / 2;
		}
		for ( var fi = world.Models[0].FirstFace; fi < world.Models[0].FirstFace + world.Models[0].NumFaces; fi++ )
		{
			var face = world.Faces[fi];
			if ( face.NumEdges < 3 || face.DispInfo >= 0 || (face.TexInfo >= 0 && (world.TexInfos[face.TexInfo].Flags & NotFloor) != 0) ) continue;
			Floor( world.FaceVertices( fi ) );
		}
		for ( var di = 0; di < world.DispInfos.Length; di++ )
		{
			if ( world.Planes[world.Faces[world.DispInfos[di].MapFace].Plane].Normal.Z <= 0 ) continue;
			foreach ( var quad in BrushGeometry.Displacement( world, di ) )
			{
				if ( Cross( quad.Points ).Z < 0 ) quad.Points.Reverse();
				Floor( quad.Points );
			}
		}
		var step = MathF.Max( 32, MathF.Sqrt( area / Most ) );
		var spots = new List<Vector3>();
		foreach ( var pts in floors )
		{
			float x0 = pts.Min( p => p.X ), x1 = pts.Max( p => p.X ), y0 = pts.Min( p => p.Y ), y1 = pts.Max( p => p.Y );
			var n = Cross( pts );
			for ( var x = MathF.Ceiling( x0 / step ) * step; x < x1; x += step )
				for ( var y = MathF.Ceiling( y0 / step ) * step; y < y1; y += step )
				{
					var inside = true;
					for ( var i = 0; i < pts.Count && inside; i++ )
					{
						Vector3 a = pts[i], b = pts[(i + 1) % pts.Count];
						inside = (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X) <= 0;
					}
					if ( !inside ) continue;
					var z = pts[0].Z - (n.X * (x - pts[0].X) + n.Y * (y - pts[0].Y)) / n.Z;
					foreach ( var up in new[] { 36f, 60f } )
					{
						var p = new Vector3( x, y, z + up );
						if ( p.X >= mins.X && p.Y >= mins.Y && p.Z >= mins.Z && p.X < maxs.X && p.Y < maxs.Y && p.Z < maxs.Z ) spots.Add( p );
					}
				}
		}
		return spots;
	}

	/// <summary>A polygon's normal times twice its area; Source's corners go clockwise seen from outside.</summary>
	static Vector3 Cross( List<Vector3> pts )
	{
		var sum = Vector3.Zero;
		for ( var i = 2; i < pts.Count; i++ ) sum += Vector3.Cross( pts[i] - pts[0], pts[i - 1] - pts[0] );
		return sum;
	}

	/// <summary>How far a grid's light at a point (0..1 across it) is from the light a surface there should have, as seen on screen.</summary>
	public static float Difference( Vector3[] cube, int n, Vector3 p, Vector3 normal, Vector3 light )
	{
		var sum = Vector3.Zero;
		for ( var k = 0; k < 3; k++ ) sum += At( cube, n, p, normal[k] > 0 ? k : k + 3 ) * (normal[k] * normal[k]);
		var d = Vector3.Abs( Display( sum ) - Display( light ) );
		return (d.X + d.Y + d.Z) / 3;
	}

	/// <summary>The light a probe grid gives at a point (0..1 across it), as the graphics card blends it.</summary>
	static Vector3 At( Vector3[] cube, int n, Vector3 p, int face )
	{
		var g = Vector3.Clamp( p * n - new Vector3( 0.5f ), Vector3.Zero, new Vector3( n - 1 ) );
		int x = Math.Min( (int)g.X, n - 2 ), y = Math.Min( (int)g.Y, n - 2 ), z = Math.Min( (int)g.Z, n - 2 );
		var f = g - new Vector3( x, y, z );
		var sum = Vector3.Zero;
		for ( var k = 0; k < 8; k++ )
		{
			int dx = k & 1, dy = k >> 1 & 1, dz = k >> 2;
			var w = (dx == 1 ? f.X : 1 - f.X) * (dy == 1 ? f.Y : 1 - f.Y) * (dz == 1 ? f.Z : 1 - f.Z);
			sum += cube[(((z + dz) * n + y + dy) * n + x + dx) * 6 + face] * w;
		}
		return sum;
	}

	/// <summary>How different a grid's light at a point looks from the right one, 0 to 1, in display brightness.</summary>
	static float Difference( Vector3[] cube, int n, Vector3 p, Vector3[] truth, int at )
	{
		var sum = 0f;
		for ( var f = 0; f < 6; f++ )
		{
			var d = Vector3.Abs( Display( At( cube, n, p, f ) ) - Display( truth[at + f] ) );
			sum += d.X + d.Y + d.Z;
		}
		return sum / 18;
	}

	/// <summary>How different two grids of n x n x n probes look on average, 0 to 1, in display brightness.</summary>
	public static float Difference( Vector3[] a, Vector3[] b )
	{
		var sum = 0f;
		for ( var i = 0; i < a.Length; i++ ) sum += Vector3.Dot( Vector3.Abs( Display( a[i] ) - Display( b[i] ) ), Vector3.One );
		return sum / (a.Length * 3);
	}

	/// <summary>How different the light of a prop's grid looks from what the engine gives whatever else is at these points
	/// (players, moving things): those inside the grid's box would be lit by it too.</summary>
	public static float Difference( Vector3[] cube, int n, Vector3 mins, Vector3 maxs, IEnumerable<Vector3> points, LeafAmbient leaf, ModelLighting direct )
	{
		const int Most = 300;
		var inside = points.Where( p => Vector3.Clamp( p, mins, maxs ) == p ).ToList();
		var sum = 0f; var count = 0;
		var truth = new Vector3[6];
		for ( var i = 0; i < inside.Count; i += 1 + inside.Count / Most )
		{
			Array.Clear( truth );
			if ( !leaf.Sample( inside[i], truth, 0 ) ) continue;
			direct.AddDirect( inside[i], truth, 0 );
			sum += Difference( cube, n, (inside[i] - mins) / (maxs - mins), truth, 0 );
			count++;
		}
		return count == 0 ? 0 : sum / count;
	}

	static bool Dark( Vector3[] cube, int n, Vector3 p, Vector3[] truth, int at )
	{
		float a = 0, b = 0;
		for ( var f = 0; f < 6; f++ ) { a += Vector3.Dot( At( cube, n, p, f ), Vector3.One ); b += Vector3.Dot( truth[at + f], Vector3.One ); }
		return a < b / 2;
	}

	static Vector3 Display( Vector3 c ) => new( Gamma( c.X ), Gamma( c.Y ), Gamma( c.Z ) );
	static float Gamma( float v ) => MathF.Pow( Math.Clamp( v, 0, 1 ), 1 / 2.2f );

	/// <summary>Cells inside walls take their open neighbours' light, so bilinear sampling next to a wall doesn't fade to black.</summary>
	static void Dilate( Vector3[] cube, bool[] filled, int n, int passes )
	{
		var acc = new Vector3[6];
		for ( var pass = 0; pass < passes; pass++ )
		{
			var add = new List<(int C, Vector3[] V)>();
			for ( var c = 0; c < filled.Length; c++ )
			{
				if ( filled[c] ) continue;
				int x = c % n, y = c / n % n, z = c / (n * n);
				Array.Clear( acc );
				var k = 0;
				for ( var dz = -1; dz <= 1; dz++ )
					for ( var dy = -1; dy <= 1; dy++ )
						for ( var dx = -1; dx <= 1; dx++ )
						{
							int xx = x + dx, yy = y + dy, zz = z + dz;
							if ( xx < 0 || yy < 0 || zz < 0 || xx >= n || yy >= n || zz >= n ) continue;
							var o = (zz * n + yy) * n + xx;
							if ( !filled[o] ) continue;
							for ( var f = 0; f < 6; f++ ) acc[f] += cube[o * 6 + f];
							k++;
						}
				if ( k == 0 ) continue;
				var v = new Vector3[6];
				for ( var f = 0; f < 6; f++ ) v[f] = acc[f] / k;
				add.Add( (c, v) );
			}
			if ( add.Count == 0 ) break;
			foreach ( var (c, v) in add ) { Array.Copy( v, 0, cube, c * 6, 6 ); filled[c] = true; }
		}
	}

	/// <summary>A colour as four 16-bit halves, the last one 1.</summary>
	static void EncodeHalf( Vector3 v, byte[] d, int o )
	{
		void One( int at, float x ) => BitConverter.TryWriteBytes( d.AsSpan( at ), BitConverter.HalfToUInt16Bits( (Half)MathF.Min( x, 65504 ) ) );
		One( o, v.X ); One( o + 2, v.Y ); One( o + 4, v.Z ); One( o + 6, 1 );
	}
}

/// <summary>vrad's leaf ambient cubes (what the engine lights models with), blended the way the engine does.</summary>
sealed class LeafAmbient
{
	readonly BspWorld world;
	readonly byte[] index, samples, leafBytes;
	readonly int leafSize, leafCount;
	public readonly bool Hdr;

	LeafAmbient( BspWorld world, byte[] index, byte[] samples, byte[] leafBytes, int leafSize, bool hdr )
	{
		this.world = world; this.index = index; this.samples = samples; this.leafBytes = leafBytes; this.leafSize = leafSize; Hdr = hdr;
		leafCount = leafBytes.Length / leafSize;
	}

	/// <summary>The ambient data in the given lighting space, or null when the map has none there (or it's all black).</summary>
	public static LeafAmbient? Load( Bsp bsp, BspWorld world, bool hdr )
	{
		var index = bsp.Lump( hdr ? 51 : 52 ); // LUMP_LEAF_AMBIENT_INDEX(_HDR)
		var samples = bsp.Lump( hdr ? 55 : 56 ); // LUMP_LEAF_AMBIENT_LIGHTING_HDR = 55, LDR = 56
		var leafBytes = bsp.Lump( 10 );
		var leafSize = bsp.LumpVersion( 10 ) == 0 ? 56 : 32;
		if ( index.Length == 0 || samples.Length < 28 || index.Length / 4 < leafBytes.Length / leafSize ) return null;
		var any = false;
		for ( var i = 0; i + 28 <= samples.Length && !any; i += 28 )
			for ( var k = 0; k < 24 && !any; k++ ) any = samples[i + k] != 0;
		return any ? new LeafAmbient( world, index, samples, leafBytes, leafSize, hdr ) : null;
	}

	/// <summary>The ambient cube at a point (s&box order +X +Y +Z -X -Y -Z) into cube[at..at+6]; false in solid space.
	/// An empty cube array only tests whether the point is in open space with samples.</summary>
	public bool Sample( Vector3 p, Vector3[] cube, int at )
	{
		var leaf = world.LeafAt( p );
		if ( leaf < 0 || leaf >= leafCount ) return false;
		var lo = leaf * leafSize;
		if ( (BitConverter.ToInt32( leafBytes, lo ) & 1) != 0 ) return false;
		int count = BitConverter.ToUInt16( index, leaf * 4 ), first = BitConverter.ToUInt16( index, leaf * 4 + 2 );
		if ( count == 0 ) return false;
		if ( cube.Length == 0 ) return true;
		var lmin = new Vector3( BitConverter.ToInt16( leafBytes, lo + 8 ), BitConverter.ToInt16( leafBytes, lo + 10 ), BitConverter.ToInt16( leafBytes, lo + 12 ) );
		var lmax = new Vector3( BitConverter.ToInt16( leafBytes, lo + 14 ), BitConverter.ToInt16( leafBytes, lo + 16 ), BitConverter.ToInt16( leafBytes, lo + 18 ) );
		Span<Vector3> sum = stackalloc Vector3[6];
		var total = 0f;
		for ( var s = first; s < first + count && (s + 1) * 28 <= samples.Length; s++ )
		{
			var so = s * 28;
			var sp = lmin + (lmax - lmin) * new Vector3( samples[so + 24], samples[so + 25], samples[so + 26] ) / 255f;
			// Mod_LeafAmbientColorAtPos: inverse square distance
			var wgt = 1f / (Vector3.DistanceSquared( sp, p ) + 1f);
			total += wgt;
			for ( var f = 0; f < 6; f++ )
			{
				var o = so + f * 4;
				// c * 2^e, without the / 255 that lightmaps have: vrad stores these cubes in 0..1, and the engine reads them with
				// ColorRGBExp32ToVector, which multiplies by 255 ("Why is there a factor of 255 built into this?", mathlib)
				sum[f] += new Vector3( samples[o], samples[o + 1], samples[o + 2] ) * MathF.Pow( 2, (sbyte)samples[o + 3] ) * wgt;
			}
		}
		if ( total <= 0 ) return false;
		// Source cube order +X -X +Y -Y +Z -Z to s&box's +X +Y +Z -X -Y -Z
		cube[at] = sum[0] / total; cube[at + 1] = sum[2] / total; cube[at + 2] = sum[4] / total;
		cube[at + 3] = sum[1] / total; cube[at + 4] = sum[3] / total; cube[at + 5] = sum[5] / total;
		return true;
	}
}
