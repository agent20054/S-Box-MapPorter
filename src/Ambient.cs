using System.Numerics;
using System.Text;

namespace MapPorter;

/// <summary>GMod's ambient light for models: vrad stores, per BSP leaf, a few ambient cubes (light arriving along
/// +X -X +Y -Y +Z -Z) that the engine blends to light props and players. This resamples them on a regular grid in
/// s&box's light probe volume layout, so moving and static props get the same light they get in GMod.</summary>
static class AmbientProbes
{
	public sealed record Block( Vector3 Mins, Vector3 Maxs, int N, int Offset );

	/// <summary>Writes the probe file (RGBE, base64) and returns one probe block per region of open space: s&box face order
	/// +X +Y +Z -X -Y -Z stacked along z, x fastest. Values are multiplied by scale.</summary>
	public static List<Block>? Write( LeafAmbient leafAmbient, ModelLighting? direct, Vector3 mins, Vector3 maxs, string path, Action<string> log, int budget = 800_000,
		List<(Vector3 Mins, Vector3 Maxs)>? thresholds = null )
	{
		bool Sample( Vector3 p, Vector3[] cube, int at )
		{
			if ( !leafAmbient.Sample( p, cube, at ) ) return false;
			if ( cube.Length > 0 ) direct?.AddDirect( p, cube, at );
			return true;
		}
		var hdr = leafAmbient.Hdr;

		// blocks of N^3 probes; only blocks that hold open space get a volume. Finest spacing that fits the budget.
		const int N = 16;
		var size = maxs - mins;
		float spacing = 0;
		var open = new List<(int X, int Y, int Z)>();
		foreach ( var sp in new[] { 64f, 96f, 128f, 160f, 192f, 256f, 320f, 384f, 512f } )
		{
			spacing = sp;
			var bs = sp * N;
			int bx = (int)MathF.Ceiling( size.X / bs ), by = (int)MathF.Ceiling( size.Y / bs ), bz = (int)MathF.Ceiling( size.Z / bs );
			open.Clear();
			for ( var z = 0; z < bz; z++ )
				for ( var y = 0; y < by; y++ )
					for ( var x = 0; x < bx; x++ )
					{
						var bmin = mins + new Vector3( x, y, z ) * bs;
						var any = false;
						for ( var i = 0; i < 4 * 4 * 4 && !any; i++ )
							any = Sample( bmin + new Vector3( i % 4 + 0.5f, i / 4 % 4 + 0.5f, i / 16 + 0.5f ) * (bs / 4), [], 0 );
						if ( any ) open.Add( (x, y, z) );
					}
			if ( open.Count * N * N * N <= budget ) break;
		}

		var blocks = new List<Block>();
		var bsz = spacing * N;
		var cells = N * N * N;
		// room thresholds (doorways, airlocks, lift shafts): a fine volume each, so probes sit on both sides of the
		// opening a few units apart instead of one coarse probe blending the two rooms
		const int TN = 8;
		var tcells = TN * TN * TN;
		thresholds ??= [];
		var bytes = new byte[open.Count * cells * 6 * 4 + thresholds.Count * tcells * 6 * 4];
		var used = 0;
		var cube = new Vector3[cells * 6];
		var filled = new bool[cells];
		var openCells = 0;
		foreach ( var (bx, by, bz) in open )
		{
			var bmin = mins + new Vector3( bx, by, bz ) * bsz;
			Array.Clear( filled );
			// each probe traces to the lights around it: spread over the cores
			Parallel.For( 0, cells, c =>
			{
				int x = c % N, y = c / N % N, z = c / (N * N);
				if ( Sample( bmin + new Vector3( x + 0.5f, y + 0.5f, z + 0.5f ) * spacing, cube, c * 6 ) ) filled[c] = true;
			} );
			var any = 0;
			for ( var c = 0; c < cells; c++ ) if ( filled[c] ) any++;
			if ( any == 0 ) continue;
			openCells += any;
			Dilate( cube, filled, N );
			var offset = used;
			for ( var c = 0; c < cells; c++ )
			{
				int x = c % N, y = c / N % N, z = c / (N * N);
				for ( var f = 0; f < 6; f++ )
					EncodeRgbe( cube[c * 6 + f], bytes, offset + (((f * N + z) * N + y) * N + x) * 4 );
			}
			used += cells * 6 * 4;
			blocks.Add( new Block( bmin, bmin + new Vector3( bsz ), N, offset ) );
		}
		var coarse = blocks.Count;
		var tcube = new Vector3[tcells * 6];
		var tfilled = new bool[tcells];
		foreach ( var (tmin, tmax) in thresholds )
		{
			var step = (tmax - tmin) / TN;
			Array.Clear( tfilled );
			Parallel.For( 0, tcells, c =>
			{
				int x = c % TN, y = c / TN % TN, z = c / (TN * TN);
				if ( Sample( tmin + new Vector3( x + 0.5f, y + 0.5f, z + 0.5f ) * step, tcube, c * 6 ) ) tfilled[c] = true;
			} );
			if ( !tfilled.Any( f => f ) ) continue;
			Dilate( tcube, tfilled, TN );
			var offset = used;
			for ( var c = 0; c < tcells; c++ )
			{
				int x = c % TN, y = c / TN % TN, z = c / (TN * TN);
				for ( var f = 0; f < 6; f++ )
					EncodeRgbe( tcube[c * 6 + f], bytes, offset + (((f * TN + z) * TN + y) * TN + x) * 4 );
			}
			used += tcells * 6 * 4;
			blocks.Add( new Block( tmin, tmax, TN, offset ) );
		}
		if ( blocks.Count == 0 ) { log( "  ambient light: no probe landed in open space, skipped" ); return null; }
		File.WriteAllText( path, Convert.ToBase64String( bytes, 0, used ) );
		log( $"  GMod ambient light: {coarse} probe volumes, a probe every {spacing:0} units, {openCells:n0} in open space ({(hdr ? "HDR" : "LDR")}); {blocks.Count - coarse} fine volumes at room thresholds" );
		return blocks;
	}

	/// <summary>Cells inside walls take their open neighbours' light, so bilinear sampling next to a wall doesn't fade to black.</summary>
	static void Dilate( Vector3[] cube, bool[] filled, int n )
	{
		var acc = new Vector3[6];
		for ( var pass = 0; pass < n * 2; pass++ )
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

	static Vector3 Rgbe( byte[] d, int o ) => new Vector3( d[o], d[o + 1], d[o + 2] ) * (MathF.Pow( 2, (sbyte)d[o + 3] ) / 255f);

	static void EncodeRgbe( Vector3 v, byte[] d, int o )
	{
		var m = MathF.Max( v.X, MathF.Max( v.Y, v.Z ) );
		if ( m <= 1e-6f ) { d[o] = d[o + 1] = d[o + 2] = 0; d[o + 3] = 0; return; }
		var e = (int)MathF.Ceiling( MathF.Log2( m ) );
		e = Math.Clamp( e, -128, 127 );
		var s = 255f / MathF.Pow( 2, e );
		d[o] = (byte)Math.Clamp( MathF.Round( v.X * s ), 0, 255 );
		d[o + 1] = (byte)Math.Clamp( MathF.Round( v.Y * s ), 0, 255 );
		d[o + 2] = (byte)Math.Clamp( MathF.Round( v.Z * s ), 0, 255 );
		d[o + 3] = (byte)(sbyte)e;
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
