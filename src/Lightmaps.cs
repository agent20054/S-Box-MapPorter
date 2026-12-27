using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;

namespace MapPorter;

/// <summary>GMod's own baked lighting (vrad's lightmaps) read from the .bsp, sampled per face.</summary>
sealed class GmodLighting
{
	readonly byte[] data;
	readonly (int Ofs, byte Style, int MinS, int MinT, int W, int H)[] faces;
	readonly byte[][] styles;
	/// <summary>The light styles drawn: 0 (static lights) plus the switchable lights that start on. vrad stores each of a
	/// face's up to four styles as its own block of luxels; the engine adds the blocks of the styles that are on.</summary>
	public readonly HashSet<int> OnStyles = [0];
	readonly Vector4[] lmS, lmT;
	public readonly bool Hdr;

	public GmodLighting( Bsp bsp, BspWorld world )
	{
		var hdr = bsp.Lump( 53 );
		var hdrFaces = bsp.Lump( 58 );
		Hdr = hdr.Length > 0 && hdrFaces.Length == world.Faces.Length * 56;
		data = Hdr ? hdr : bsp.Lump( 8 );
		var fb = Hdr ? hdrFaces : bsp.Lump( 7 );
		faces = new (int, byte, int, int, int, int)[fb.Length / 56];
		styles = new byte[fb.Length / 56][];
		for ( var i = 0; i < faces.Length; i++ )
		{
			var o = i * 56;
			faces[i] = (BitConverter.ToInt32( fb, o + 20 ), fb[o + 16], BitConverter.ToInt32( fb, o + 28 ), BitConverter.ToInt32( fb, o + 32 ),
				BitConverter.ToInt32( fb, o + 36 ), BitConverter.ToInt32( fb, o + 40 ));
			styles[i] = [fb[o + 16], fb[o + 17], fb[o + 18], fb[o + 19]];
		}
		var tb = bsp.Lump( 6 );
		var n = tb.Length / 72;
		lmS = new Vector4[n]; lmT = new Vector4[n];
		bumped = new bool[n];
		for ( var i = 0; i < n; i++ ) bumped[i] = (BitConverter.ToInt32( tb, i * 72 + 64 ) & 0x800) != 0; // SURF_BUMPLIGHT
		for ( var i = 0; i < n; i++ )
		{
			var o = i * 72 + 32;
			lmS[i] = new Vector4( BitConverter.ToSingle( tb, o ), BitConverter.ToSingle( tb, o + 4 ), BitConverter.ToSingle( tb, o + 8 ), BitConverter.ToSingle( tb, o + 12 ) );
			lmT[i] = new Vector4( BitConverter.ToSingle( tb, o + 16 ), BitConverter.ToSingle( tb, o + 20 ), BitConverter.ToSingle( tb, o + 24 ), BitConverter.ToSingle( tb, o + 28 ) );
		}
		texInfoOf = world.Faces.Select( f => f.TexInfo ).ToArray();
	}

	readonly int[] texInfoOf;
	readonly bool[] bumped;

	public bool HasData => data.Length > 0;

	public bool Has( int face ) => face >= 0 && face < faces.Length && faces[face].Ofs >= 0 && faces[face].Style != 255 && data.Length > 0;

	/// <summary>Linear light at a world position on a face: bilinear between its luxels, as GMod draws it.</summary>
	public Vector3 Sample( int face, Vector3 pos )
	{
		var ti = texInfoOf[face];
		var f = faces[face];
		return Luxels( face, Vector3.Dot( new Vector3( lmS[ti].X, lmS[ti].Y, lmS[ti].Z ), pos ) + lmS[ti].W - f.MinS,
			Vector3.Dot( new Vector3( lmT[ti].X, lmT[ti].Y, lmT[ti].Z ), pos ) + lmT[ti].W - f.MinT );
	}

	/// <summary>Displacements are not projected: VBSP spreads their lightmap evenly over the grid, from the start corner
	/// (CCoreDispSurface::CalcLuxelCoords), so u runs along the grid's columns and v along its rows, 0..1.</summary>
	public Vector3 SampleGrid( int face, float u, float v ) => Luxels( face, u * faces[face].W, v * faces[face].H );

	Vector3 Luxels( int face, float s, float t )
	{
		var f = faces[face];
		s = Math.Clamp( s, 0, f.W ); t = Math.Clamp( t, 0, f.H );
		int s0 = (int)MathF.Floor( s ), t0 = (int)MathF.Floor( t );
		int s1 = Math.Min( s0 + 1, f.W ), t1 = Math.Min( t0 + 1, f.H );
		float fs = s - s0, ft = t - t0;
		var stride = f.W + 1;
		// a bump-mapped face (SURF_BUMPLIGHT) stores four lightmaps per style: the flat one, then three bump directions
		var block = stride * (f.H + 1) * 4 * (bumped[texInfoOf[face]] ? 4 : 1);
		var st = styles[face];
		Vector3 L( int x, int y )
		{
			var sum = Vector3.Zero;
			for ( var k = 0; k < 4 && st[k] != 255; k++ )
				if ( OnStyles.Contains( st[k] ) ) sum += Luxel( f.Ofs + k * block + (y * stride + x) * 4 );
			return Hdr ? sum : AsDrawn( sum );
		}
		return Vector3.Lerp( Vector3.Lerp( L( s0, t0 ), L( s1, t0 ), fs ), Vector3.Lerp( L( s0, t1 ), L( s1, t1 ), fs ), ft );
	}

	/// <summary>An LDR luxel the way Source's shaders see it. The engine packs LDR lightmaps into 8 bit textures with a
	/// plain 2.2 gamma at half brightness (mathlib's lineartolightmap), but the shader's sampler undoes it with the sRGB
	/// curve, then scales by 2^2.2 (LIGHT_MAP_SCALE). The curves agree near white and part in the dark, where Source comes
	/// out up to several times brighter, each channel by its own amount. HDR lightmaps are linear and have none of this.</summary>
	static Vector3 AsDrawn( Vector3 light )
	{
		static float One( float v )
		{
			var stored = Math.Clamp( MathF.Pow( MathF.Max( v, 0 ), 1 / 2.2f ) * 0.5f, 0, 1 );
			return (stored <= 0.04045f ? stored / 12.92f : MathF.Pow( (stored + 0.055f) / 1.055f, 2.4f )) * MathF.Pow( 2, 2.2f );
		}
		return new Vector3( One( light.X ), One( light.Y ), One( light.Z ) );
	}

	/// <summary>vrad numbers the lights the map switches from here; the ones before are fixed flicker patterns.</summary>
	public const int FirstSwitchable = 32;

	/// <summary>The switchable lights that reach a face.</summary>
	public int[] SwitchableStyles( int face ) => styles[face].TakeWhile( s => s != 255 ).Where( s => s >= FirstSwitchable ).Select( s => (int)s ).Order().ToArray();

	/// <summary>How many luxels a face's lightmap has across and down.</summary>
	public (int W, int H) LuxelCount( int face ) => (faces[face].W + 1, faces[face].H + 1);

	/// <summary>One luxel of a face, as the compiler stored it: linear light, the styles in `on` added up. For a bump-mapped
	/// face this is the flat one of its four lightmaps, which is the one GMod draws (checked against screenshots of it).</summary>
	public Vector3 LuxelAt( int face, int x, int y, IReadOnlySet<int> on )
	{
		var f = faces[face];
		var stride = f.W + 1;
		var block = stride * (f.H + 1) * 4 * (bumped[texInfoOf[face]] ? 4 : 1);
		var sum = Vector3.Zero;
		for ( var k = 0; k < 4 && styles[face][k] != 255; k++ )
			if ( on.Contains( styles[face][k] ) ) sum += Luxel( f.Ofs + k * block + (y * stride + x) * 4 );
		return sum;
	}

	/// <summary>Where a point of a face lies in its lightmap, in luxels.</summary>
	public Vector2 LuxelPosition( int face, Vector3 pos )
	{
		var ti = texInfoOf[face];
		var f = faces[face];
		return new( Vector3.Dot( new Vector3( lmS[ti].X, lmS[ti].Y, lmS[ti].Z ), pos ) + lmS[ti].W - f.MinS,
			Vector3.Dot( new Vector3( lmT[ti].X, lmT[ti].Y, lmT[ti].Z ), pos ) + lmT[ti].W - f.MinT );
	}

	Vector3 Luxel( int o )
	{
		if ( o < 0 || o + 4 > data.Length ) return Vector3.Zero;
		var scale = MathF.Pow( 2, (sbyte)data[o + 3] ) / 255f;
		return new Vector3( data[o], data[o + 1], data[o + 2] ) * scale;
	}
}

/// <summary>s&box's lightmap unwrap (LightmapUnwrap in the engine), reproduced so the converter can lay out its own lightmap
/// exactly where s&box will look for it: the engine always unwraps meshes itself from their geometry and luxel size.</summary>
static class SboxUnwrap
{
	public sealed record Charts( Vector2[] Uvs, int[] Chart, Vector2[] Extents );

	public static Vector2[] Pack( Charts charts, float luxelSize, out (int X, int Y) size )
	{
		var corners = ShelfPack( Sizes( charts, luxelSize ), out size );
		var r = new Vector2[charts.Uvs.Length];
		for ( var i = 0; i < r.Length; i++ )
		{
			var c = charts.Chart[i / 3];
			if ( c >= 0 ) r[i] = charts.Uvs[i] / luxelSize + new Vector2( 1, 1 ) + new Vector2( corners[c].X, corners[c].Y );
		}
		return r;
	}

	public static (int X, int Y) Size( Charts charts, float luxelSize ) { ShelfPack( Sizes( charts, luxelSize ), out var s ); return s; }

	static (int X, int Y)[] Sizes( Charts charts, float luxelSize ) =>
		charts.Extents.Select( x => ((int)MathF.Ceiling( x.X / luxelSize ) + 2, (int)MathF.Ceiling( x.Y / luxelSize ) + 2) ).ToArray();

	public static Charts Split( Vector3[] corners, int[] groups )
	{
		var count = corners.Length / 3;
		var normals = new Vector3[count];
		var areas = new float[count];
		for ( var i = 0; i < count; i++ )
		{
			var c = Vector3.Cross( corners[i * 3 + 1] - corners[i * 3], corners[i * 3 + 2] - corners[i * 3] );
			var len = c.Length();
			areas[i] = len > 1e-9f ? len : 0;
			normals[i] = areas[i] > 0 ? c / areas[i] : default;
		}
		var across = new int[count * 3];
		Array.Fill( across, -1 );
		var points = new Dictionary<(int, int, int), int>();
		int Point( Vector3 p )
		{
			var k = (BitConverter.SingleToInt32Bits( p.X ), BitConverter.SingleToInt32Bits( p.Y ), BitConverter.SingleToInt32Bits( p.Z ));
			if ( !points.TryGetValue( k, out var r ) ) points[k] = r = points.Count;
			return r;
		}
		var edges = new Dictionary<(int, int), int>();
		for ( var j = 0; j < count * 3; j++ )
		{
			var a = Point( corners[j] );
			var b = Point( corners[j - j % 3 + (j + 1) % 3] );
			var key = a < b ? (a, b) : (b, a);
			if ( edges.TryGetValue( key, out var other ) ) { across[j] = other / 3; across[other] = j / 3; }
			else edges[key] = j;
		}
		var chart = new int[count];
		Array.Fill( chart, -1 );
		var uvs = new Vector2[count * 3];
		var extents = new List<Vector2>();
		var members = new List<int>();
		var id = 0;
		void Join( int t )
		{
			int lo = t, hi = t;
			if ( groups.Length != 0 )
			{
				while ( lo > 0 && groups[lo - 1] == groups[t] ) lo--;
				while ( hi < count - 1 && groups[hi + 1] == groups[t] ) hi++;
			}
			for ( var l = lo; l <= hi; l++ ) if ( chart[l] < 0 ) { chart[l] = id; members.Add( l ); }
		}
		foreach ( var seed in Enumerable.Range( 0, count ).OrderByDescending( t => areas[t] ) )
		{
			if ( chart[seed] >= 0 || areas[seed] == 0 ) continue;
			id = extents.Count;
			var n = normals[seed];
			members.Clear();
			Join( seed );
			for ( var m = 0; m < members.Count; m++ )
				for ( var k = 0; k < 3; k++ )
				{
					var o = across[members[m] * 3 + k];
					if ( o >= 0 && chart[o] < 0 && areas[o] > 0 && Vector3.Dot( normals[o], n ) >= 0.7071f ) Join( o );
				}
			Vector3 axisU = default, axisV = default; Vector2 min = default, max = default;
			var best = float.MaxValue;
			for ( var e = 0; e < 3; e++ )
			{
				var edge = corners[seed * 3 + (e + 1) % 3] - corners[seed * 3 + e];
				edge -= n * Vector3.Dot( edge, n );
				if ( edge.Length() < 1e-6f ) continue;
				var u = Vector3.Normalize( edge );
				var v = Vector3.Cross( n, u );
				var lo = new Vector2( float.MaxValue, float.MaxValue ); var hi = new Vector2( float.MinValue, float.MinValue );
				foreach ( var t in members )
					for ( var k = 0; k < 3; k++ )
					{
						var p = new Vector2( Vector3.Dot( corners[t * 3 + k], u ), Vector3.Dot( corners[t * 3 + k], v ) );
						lo = Vector2.Min( lo, p ); hi = Vector2.Max( hi, p );
					}
				var area = (hi.X - lo.X) * (hi.Y - lo.Y);
				if ( area >= best ) continue;
				var wide = hi.X - lo.X >= hi.Y - lo.Y;
				best = area;
				axisU = wide ? u : v; axisV = wide ? v : u;
				min = wide ? lo : new Vector2( lo.Y, lo.X );
				max = wide ? hi : new Vector2( hi.Y, hi.X );
			}
			foreach ( var t in members )
				for ( var k = 0; k < 3; k++ )
					uvs[t * 3 + k] = new Vector2( Vector3.Dot( corners[t * 3 + k], axisU ), Vector3.Dot( corners[t * 3 + k], axisV ) ) - min;
			extents.Add( max - min );
		}
		return new Charts( uvs, chart, extents.ToArray() );
	}

	public static (int X, int Y)[] ShelfPack( IReadOnlyList<(int X, int Y)> sizes, out (int X, int Y) size )
	{
		var r = new (int X, int Y)[sizes.Count];
		long sum = 0; var maxX = 1;
		foreach ( var s in sizes ) { sum += (long)s.X * s.Y; maxX = Math.Max( maxX, s.X ); }
		var width = Math.Max( maxX, (int)MathF.Ceiling( MathF.Sqrt( sum ) ) );
		int x = 0, y = 0, row = 0, fill = 0;
		foreach ( var i in Enumerable.Range( 0, sizes.Count ).OrderByDescending( i => sizes[i].Y ) )
		{
			if ( x + sizes[i].X > width ) { x = 0; y += row; row = 0; }
			r[i] = (x, y);
			x += sizes[i].X;
			row = Math.Max( row, sizes[i].Y );
			fill = Math.Max( fill, x );
		}
		size = (fill, y + row);
		return r;
	}
}

/// <summary>One mesh to lightmap: its MeshComponent JSON, its scale, and its triangles in the order s&box reads them.</summary>
sealed record LightmapMesh( JsonObject Component, float Scale, List<LightTriangle> Triangles );

/// <summary>A triangle as s&box unwraps it (its mesh-local corners, exactly as written) and where GMod's lightmap is sampled for it.</summary>
readonly record struct LightTriangle( Vector3 A, Vector3 B, Vector3 C, Vector3 LA, Vector3 LB, Vector3 LC, int Face, bool Grid = false );

/// <summary>Writes GMod's lighting into an s&box scene lightmap: lays the meshes out the way the engine will unwrap them,
/// fills each luxel from the .bsp's lightmaps, and points the scene's Lightmap at the textures.</summary>
static class LightmapWriter
{
	public const int MaxSize = 4096;

	/// <summary>The lightmap coordinates s&box itself gave each mesh's corners, as the MpPrtLightmapProbe component in the
	/// scene writes them when the map is opened in the editor: by each mesh's LightmapOffset, every triangle's corners.</summary>
	static Dictionary<string, Dictionary<string, List<(Vector3 P, Vector2 Uv)[]>>> ReadEngineUvs( string path )
	{
		var r = new Dictionary<string, Dictionary<string, List<(Vector3, Vector2)[]>>>();
		Dictionary<string, List<(Vector3, Vector2)[]>>? cur = null;
		var pending = new List<(Vector3, Vector2)>();
		var ci = CultureInfo.InvariantCulture;
		foreach ( var line in File.ReadLines( path ) )
		{
			var a = line.Split( ' ' );
			if ( a[0] == "M" ) { cur = new(); r[a[1]] = cur; pending.Clear(); continue; }
			if ( cur is null || a.Length < 2 ) continue;
			var p = a[0].Split( ',' ); var u = a[1].Split( ',' );
			pending.Add( (new Vector3( float.Parse( p[0], ci ), float.Parse( p[1], ci ), float.Parse( p[2], ci ) ), new Vector2( float.Parse( u[0], ci ), float.Parse( u[1], ci ) )) );
			if ( pending.Count == 3 )
			{
				var key = TriKey( pending[0].Item1, pending[1].Item1, pending[2].Item1 );
				if ( !cur.TryGetValue( key, out var list ) ) cur[key] = list = new();
				list.Add( pending.ToArray() );
				pending.Clear();
			}
		}
		return r;
	}

	static string PosKey( Vector3 v ) => $"{MathF.Round( v.X, 2 ):0.##},{MathF.Round( v.Y, 2 ):0.##},{MathF.Round( v.Z, 2 ):0.##}";
	static string TriKey( Vector3 a, Vector3 b, Vector3 c )
	{
		var k = new[] { PosKey( a ), PosKey( b ), PosKey( c ) };
		Array.Sort( k, StringComparer.Ordinal );
		return string.Join( "|", k );
	}

	public static string Write( GmodLighting gm, List<LightmapMesh> meshes, JsonObject lightmapSettings, string projectRoot, string mapName, Action<string> log, string? engineUvsPath = null, int maxSize = MaxSize, string? folder = null )
	{
		var engineUvs = engineUvsPath is not null && File.Exists( engineUvsPath ) ? ReadEngineUvs( engineUvsPath ) : null;
		int engineMeshes = 0, engineTris = 0, predictedTris = 0;
		if ( !gm.HasData ) return "the map has no baked lighting";
		// MP_LM_ROT=split: test which corner each triangle starts at in s&box (mesh i uses rotation i % 3)
		var rotTest = Environment.GetEnvironmentVariable( "MP_LM_ROT" ) == "split";
		if ( rotTest )
			for ( var mi = 0; mi < meshes.Count; mi++ )
			{
				var k = mi % 6;
				if ( k == 0 ) continue;
				var tris = meshes[mi].Triangles;
				for ( var i = 0; i < tris.Count; i++ )
				{
					var t = tris[i];
					t = (k % 3) switch { 1 => new LightTriangle( t.C, t.A, t.B, t.LC, t.LA, t.LB, t.Face, t.Grid ), 2 => new LightTriangle( t.B, t.C, t.A, t.LB, t.LC, t.LA, t.Face, t.Grid ), _ => t };
					if ( k >= 3 ) t = new LightTriangle( t.A, t.C, t.B, t.LA, t.LC, t.LB, t.Face, t.Grid );
					tris[i] = t;
				}
			}
		var charts = meshes.AsParallel().AsOrdered().Select( m =>
		{
			var corners = new Vector3[m.Triangles.Count * 3];
			for ( var i = 0; i < m.Triangles.Count; i++ )
			{
				corners[i * 3] = m.Triangles[i].A * m.Scale; corners[i * 3 + 1] = m.Triangles[i].B * m.Scale; corners[i * 3 + 2] = m.Triangles[i].C * m.Scale;
			}
			return SboxUnwrap.Split( corners, Enumerable.Range( 0, m.Triangles.Count ).ToArray() );
		} ).ToArray();

		// the smallest luxel that fits the atlas
		(int X, int Y) Fit( float luxel, out (int X, int Y)[] offsets )
		{
			var sizes = charts.Select( c => SboxUnwrap.Size( c, luxel ) ).ToArray();
			offsets = SboxUnwrap.ShelfPack( sizes, out var s );
			return s;
		}
		float lo = 0.25f, hi = 1024f;
		for ( var it = 0; it < 40; it++ )
		{
			var mid = MathF.Sqrt( lo * hi );
			var s = Fit( mid, out _ );
			if ( s.X <= maxSize && s.Y <= maxSize ) hi = mid; else lo = mid;
		}
		var luxelSize = hi;
		var atlas = Fit( luxelSize, out var meshOffsets );
		int w = maxSize, h = maxSize;
		log( $"  lightmap: {meshes.Count} meshes, luxel {luxelSize:0.##} units, {atlas.X}x{atlas.Y} of {w}x{h}{(gm.Hdr ? ", HDR" : "")}" );

		var color = new Vector3[w * h];
		var filled = new bool[w * h];
		// MP_LM_DEBUG=mesh: every mesh's whole rectangle one colour, the unused atlas magenta, to check the layout in s&box
		var debugMesh = Environment.GetEnvironmentVariable( "MP_LM_DEBUG" ) == "mesh";
		var dumpPath = Environment.GetEnvironmentVariable( "MP_LM_DUMP" );
		var dump = dumpPath is null ? null : new System.Text.StringBuilder();
		var debugGradient = Environment.GetEnvironmentVariable( "MP_LM_DEBUG" ) == "gradient";
		var debugChecker = Environment.GetEnvironmentVariable( "MP_LM_DEBUG" ) == "checker" || debugGradient;
		if ( debugMesh )
		{
			Array.Fill( color, new Vector3( 1, 0, 1 ) );
			var rng = new Random( 1 );
			for ( var mi = 0; mi < meshes.Count; mi++ )
			{
				var sz = SboxUnwrap.Size( charts[mi], luxelSize );
				var c = new Vector3( 0.2f + 0.8f * rng.NextSingle(), 0.2f + 0.8f * rng.NextSingle(), 0.2f + 0.8f * rng.NextSingle() );
				if ( rotTest )
				{
					var v = 0.3f + 0.7f * rng.NextSingle();
					c = (mi % 3) switch { 0 => new Vector3( 1, v * 0.3f, 0 ), 1 => new Vector3( 0, 1, v * 0.3f ), _ => new Vector3( v * 0.3f, 0.2f, 1 ) };
				}
				for ( var y = 0; y < sz.Y; y++ ) for ( var x = 0; x < sz.X; x++ )
					{
						int px = meshOffsets[mi].X + x, py = meshOffsets[mi].Y + y;
						if ( px < w && py < h ) color[py * w + px] = c;
					}
				meshes[mi].Component["LightmapOffset"] = $"{meshOffsets[mi].X},{meshOffsets[mi].Y}";
			}
		}
		var rastered = new List<(Vector2 A, Vector2 B, Vector2 C, Func<Vector3, Vector3> Sample)>();
		for ( var mi = 0; mi < meshes.Count && !debugMesh; mi++ )
		{
			var m = meshes[mi];
			var uv = SboxUnwrap.Pack( charts[mi], luxelSize, out _ );
			var off = new Vector2( meshOffsets[mi].X, meshOffsets[mi].Y );
			m.Component["LightmapOffset"] = $"{meshOffsets[mi].X},{meshOffsets[mi].Y}";
			if ( dump is not null )
			{
				dump.Append( $"M {meshOffsets[mi].X},{meshOffsets[mi].Y} {m.Triangles.Count}\n" );
				for ( var ti = 0; ti < m.Triangles.Count; ti++ )
				{
					var t = m.Triangles[ti];
					var ch = charts[mi].Chart[ti];
					foreach ( var (c, k) in new[] { (t.A, 0), (t.B, 1), (t.C, 2) } )
					{
						var u = uv[ti * 3 + k] + off;
						dump.Append( $"{c.X:R},{c.Y:R},{c.Z:R} {u.X:R},{u.Y:R} {ch}\n" );
					}
				}
			}
			Dictionary<string, List<(Vector3 P, Vector2 Uv)[]>>? eng = null;
			if ( engineUvs is not null && engineUvs.TryGetValue( $"{meshOffsets[mi].X},{meshOffsets[mi].Y}", out eng ) ) engineMeshes++;
			var used = new Dictionary<string, int>();
			for ( var ti = 0; ti < m.Triangles.Count; ti++ )
			{
				var t = m.Triangles[ti];
				if ( charts[mi].Chart[ti] < 0 || (!debugChecker && !gm.Has( t.Face )) ) continue;
				var group = rotTest ? mi % 6 : 0;
				Vector2 ua = uv[ti * 3] + off, ub = uv[ti * 3 + 1] + off, uc = uv[ti * 3 + 2] + off;
				// where s&box really put this triangle, when the editor told us
				var key = eng is null ? null : TriKey( t.A, t.B, t.C );
				if ( key is not null && eng!.TryGetValue( key, out var cands ) )
				{
					used.TryGetValue( key, out var n );
					var e = cands[Math.Min( n, cands.Count - 1 )];
					used[key] = n + 1;
					Vector2 Find( Vector3 p ) { var k = PosKey( p ); foreach ( var c in e ) if ( PosKey( c.P ) == k ) return c.Uv; return e[0].Uv; }
					ua = Find( t.A ); ub = Find( t.B ); uc = Find( t.C );
					engineTris++;
				}
				else predictedTris++;
				Func<Vector3, Vector3> sampler = ( b ) =>
				{
					var pos = t.LA * b.X + t.LB * b.Y + t.LC * b.Z;
					if ( !debugChecker ) return t.Grid ? gm.SampleGrid( t.Face, pos.X, pos.Y ) : gm.Sample( t.Face, pos );
					if ( debugGradient )
					{
						// world-space ramps: a chart read the right way round shows straight, continuous colour ramps
						static float Fr( float v ) => v / 512f - MathF.Floor( v / 512f );
						if ( t.Grid ) return new Vector3( pos.X, pos.Y, 0.2f );
						return new Vector3( Fr( pos.X ), Fr( pos.Y ), Fr( pos.Z ) * 0.6f ) * 1.2f;
					}
					// a 128-unit world checker, in the mesh's test colour
					var odd = ((int)MathF.Floor( pos.X / 128 ) + (int)MathF.Floor( pos.Y / 128 ) + (int)MathF.Floor( pos.Z / 128 )) & 1;
					var hi = odd == 1 ? 1f : 0.25f;
					return group switch
					{
						0 => new Vector3( hi, 0.05f, 0.05f ), 1 => new Vector3( 0.05f, hi, 0.05f ), 2 => new Vector3( 0.05f, 0.05f, hi ),
						3 => new Vector3( hi, hi, 0.05f ), 4 => new Vector3( 0.05f, hi, hi ), _ => new Vector3( hi, 0.05f, hi )
					};
				};
				Raster( ua, ub, uc, sampler, color, filled, w, h );
				rastered.Add( (ua, ub, uc, sampler) );
			}
		}
		// thin faces (a trim strip narrower than a luxel) may cover no luxel centre at all: give every luxel a triangle
		// touches the face's own light, read at the nearest point of the triangle, before borrowing from neighbours
		var touched = 0;
		foreach ( var r in rastered ) touched += RasterTouching( r.A, r.B, r.C, r.Sample, color, filled, w, h );
		if ( touched > 0 ) log( $"  lightmap: {touched} luxels of faces thinner than a luxel" );
		if ( !debugMesh ) Dilate( color, filled, w, h, 3 );
		if ( engineUvs is not null ) log( $"  lightmap layout from s&box: {engineMeshes}/{meshes.Count} meshes, {engineTris} triangles ({predictedTris} predicted)" );
		else log( "  lightmap layout predicted: open the scene in s&box once, then bake again to use s&box's own layout" );
		if ( dump is not null ) File.WriteAllText( dumpPath!, dump.ToString() );

		var dirRel = $"maps/{folder ?? mapName}/{mapName}_lightmap";
		var dir = Path.Combine( projectRoot, "Assets", dirRel );
		Directory.CreateDirectory( dir );
		WritePfm( Path.Combine( dir, "irradiance.pfm" ), color, w, h );
		// all four the same size: s&box reads them with one set of lightmap coordinates
		WritePng( Path.Combine( dir, "indices.png" ), w, h, 0, 0, 0, 0 );
		WritePng( Path.Combine( dir, "strengths.png" ), w, h, 0, 0, 0, 0 );
		// highlight straight along the normal, all ambient, no baked occlusion
		WritePng( Path.Combine( dir, "direction.png" ), w, h, 128, 128, 255, 255 );

		lightmapSettings["LuxelSize"] = luxelSize;
		// s&box scales lightmap coordinates by the lightmap's Size setting, not the texture's: they must agree
		lightmapSettings["Size"] = $"Size{w}";
		// GMod's lightmaps already hold the sun and its shadows
		lightmapSettings["RealtimeSunShadows"] = false;
		lightmapSettings["Textures"] = new JsonObject
		{
			["Indices"] = new JsonObject { ["Path"] = $"{dirRel}/indices.png" },
			["Strengths"] = new JsonObject { ["Path"] = $"{dirRel}/strengths.png" },
			["Irradiance"] = new JsonObject { ["Path"] = $"{dirRel}/irradiance.pfm" },
			["Direction"] = new JsonObject { ["Path"] = $"{dirRel}/direction.png" },
		};
		return null!;
	}

	static void Raster( Vector2 a, Vector2 b, Vector2 c, Func<Vector3, Vector3> sample, Vector3[] color, bool[] filled, int w, int h )
	{
		var den = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
		if ( MathF.Abs( den ) < 1e-8f ) return;
		int x0 = Math.Max( 0, (int)MathF.Floor( MathF.Min( a.X, MathF.Min( b.X, c.X ) ) ) ), x1 = Math.Min( w - 1, (int)MathF.Ceiling( MathF.Max( a.X, MathF.Max( b.X, c.X ) ) ) );
		int y0 = Math.Max( 0, (int)MathF.Floor( MathF.Min( a.Y, MathF.Min( b.Y, c.Y ) ) ) ), y1 = Math.Min( h - 1, (int)MathF.Ceiling( MathF.Max( a.Y, MathF.Max( b.Y, c.Y ) ) ) );
		for ( var y = y0; y <= y1; y++ )
			for ( var x = x0; x <= x1; x++ )
			{
				var p = new Vector2( x + 0.5f, y + 0.5f );
				var l1 = ((b.Y - c.Y) * (p.X - c.X) + (c.X - b.X) * (p.Y - c.Y)) / den;
				var l2 = ((c.Y - a.Y) * (p.X - c.X) + (a.X - c.X) * (p.Y - c.Y)) / den;
				var l3 = 1 - l1 - l2;
				if ( l1 < -1e-4f || l2 < -1e-4f || l3 < -1e-4f ) continue;
				var i = y * w + x;
				color[i] = sample( new Vector3( l1, l2, l3 ) );
				filled[i] = true;
			}
	}

	/// <summary>Fills the empty luxels whose square the triangle touches, sampling the triangle's closest point.</summary>
	static int RasterTouching( Vector2 a, Vector2 b, Vector2 c, Func<Vector3, Vector3> sample, Vector3[] color, bool[] filled, int w, int h )
	{
		var den = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
		if ( MathF.Abs( den ) < 1e-10f ) return 0;
		int x0 = Math.Max( 0, (int)MathF.Floor( MathF.Min( a.X, MathF.Min( b.X, c.X ) ) - 1 ) ), x1 = Math.Min( w - 1, (int)MathF.Ceiling( MathF.Max( a.X, MathF.Max( b.X, c.X ) ) ) );
		int y0 = Math.Max( 0, (int)MathF.Floor( MathF.Min( a.Y, MathF.Min( b.Y, c.Y ) ) - 1 ) ), y1 = Math.Min( h - 1, (int)MathF.Ceiling( MathF.Max( a.Y, MathF.Max( b.Y, c.Y ) ) ) );
		var n = 0;
		for ( var y = y0; y <= y1; y++ )
			for ( var x = x0; x <= x1; x++ )
			{
				var i = y * w + x;
				if ( filled[i] ) continue;
				var p = new Vector2( x + 0.5f, y + 0.5f );
				var q = ClosestOnTriangle( p, a, b, c );
				// within the luxel's square
				if ( MathF.Abs( q.X - p.X ) > 0.5f || MathF.Abs( q.Y - p.Y ) > 0.5f ) continue;
				var l1 = ((b.Y - c.Y) * (q.X - c.X) + (c.X - b.X) * (q.Y - c.Y)) / den;
				var l2 = ((c.Y - a.Y) * (q.X - c.X) + (a.X - c.X) * (q.Y - c.Y)) / den;
				l1 = Math.Clamp( l1, 0, 1 ); l2 = Math.Clamp( l2, 0, 1 - l1 );
				color[i] = sample( new Vector3( l1, l2, 1 - l1 - l2 ) );
				filled[i] = true;
				n++;
			}
		return n;
	}

	static Vector2 ClosestOnTriangle( Vector2 p, Vector2 a, Vector2 b, Vector2 c )
	{
		Vector2 ab = b - a, ac = c - a, ap = p - a;
		float d1 = Vector2.Dot( ab, ap ), d2 = Vector2.Dot( ac, ap );
		if ( d1 <= 0 && d2 <= 0 ) return a;
		var bp = p - b; float d3 = Vector2.Dot( ab, bp ), d4 = Vector2.Dot( ac, bp );
		if ( d3 >= 0 && d4 <= d3 ) return b;
		var vc = d1 * d4 - d3 * d2;
		if ( vc <= 0 && d1 >= 0 && d3 <= 0 ) return a + ab * (d1 / (d1 - d3));
		var cp = p - c; float d5 = Vector2.Dot( ab, cp ), d6 = Vector2.Dot( ac, cp );
		if ( d6 >= 0 && d5 <= d6 ) return c;
		var vb = d5 * d2 - d1 * d6;
		if ( vb <= 0 && d2 >= 0 && d6 <= 0 ) return a + ac * (d2 / (d2 - d6));
		var va = d3 * d6 - d5 * d4;
		if ( va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0 ) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
		var den = 1 / (va + vb + vc);
		return a + ab * (vb * den) + ac * (vc * den);
	}

	/// <summary>Spreads each chart's edge luxels outward so filtering never reads an empty luxel.</summary>
	static void Dilate( Vector3[] color, bool[] filled, int w, int h, int passes )
	{
		for ( var p = 0; p < passes; p++ )
		{
			var add = new List<(int, Vector3)>();
			for ( var y = 0; y < h; y++ )
				for ( var x = 0; x < w; x++ )
				{
					var i = y * w + x;
					if ( filled[i] ) continue;
					var sum = Vector3.Zero; var n = 0;
					for ( var dy = -1; dy <= 1; dy++ ) for ( var dx = -1; dx <= 1; dx++ )
						{
							int nx = x + dx, ny = y + dy;
							if ( nx < 0 || ny < 0 || nx >= w || ny >= h ) continue;
							var j = ny * w + nx;
							if ( filled[j] ) { sum += color[j]; n++; }
						}
					if ( n > 0 ) add.Add( (i, sum / n) );
				}
			foreach ( var (i, c) in add ) { color[i] = c; filled[i] = true; }
		}
	}

	/// <summary>Portable float map: three floats a pixel.</summary>
	static void WritePfm( string path, Vector3[] c, int w, int h )
	{
		using var fs = File.Create( path );
		var header = Encoding.ASCII.GetBytes( $"PF\n{w} {h}\n-1.0\n" );
		fs.Write( header );
		var row = new byte[w * 12];
		// s&box's loader (Source's float bitmap) reads the rows top first, unlike the PFM convention
		for ( var y = 0; y < h; y++ )
		{
			for ( var x = 0; x < w; x++ )
			{
				var v = c[y * w + x];
				BitConverter.TryWriteBytes( row.AsSpan( x * 12 ), v.X );
				BitConverter.TryWriteBytes( row.AsSpan( x * 12 + 4 ), v.Y );
				BitConverter.TryWriteBytes( row.AsSpan( x * 12 + 8 ), v.Z );
			}
			fs.Write( row );
		}
	}

	static void WritePng( string path, int w, int h, byte r, byte g, byte b, byte a )
	{
		var px = new byte[w * h * 4];
		for ( var i = 0; i < px.Length; i += 4 ) { px[i] = r; px[i + 1] = g; px[i + 2] = b; px[i + 3] = a; }
		WritePngRgba( path, w, h, px );
	}

	/// <summary>Writes RGBA8 pixels as a PNG, the format s&box loads straight into a texture.</summary>
	public static void WritePngRgba( string path, int w, int h, byte[] rgba )
	{
		var raw = new byte[h * (w * 4 + 1)];
		for ( var y = 0; y < h; y++ )
			Buffer.BlockCopy( rgba, y * w * 4, raw, y * (w * 4 + 1) + 1, w * 4 );
		using var ms = new MemoryStream();
		ms.Write( [137, 80, 78, 71, 13, 10, 26, 10] );
		void Chunk( string type, byte[] d )
		{
			var len = BitConverter.GetBytes( d.Length ); Array.Reverse( len ); ms.Write( len );
			var td = Encoding.ASCII.GetBytes( type ).Concat( d ).ToArray();
			ms.Write( td );
			var crc = BitConverter.GetBytes( Crc( td ) ); Array.Reverse( crc ); ms.Write( crc );
		}
		var ihdr = new byte[13];
		var wb = BitConverter.GetBytes( w ); Array.Reverse( wb ); wb.CopyTo( ihdr, 0 );
		var hb = BitConverter.GetBytes( h ); Array.Reverse( hb ); hb.CopyTo( ihdr, 4 );
		ihdr[8] = 8; ihdr[9] = 6;
		Chunk( "IHDR", ihdr );
		using ( var z = new MemoryStream() )
		{
			using ( var zl = new ZLibStream( z, CompressionLevel.Optimal, true ) ) zl.Write( raw );
			Chunk( "IDAT", z.ToArray() );
		}
		Chunk( "IEND", [] );
		// an open s&box editor reads a file the moment it changes: one that is still right stays as it is, and a busy one is tried again
		var png = ms.ToArray();
		for ( var attempt = 0; ; attempt++ )
			try
			{
				if ( !File.Exists( path ) || !File.ReadAllBytes( path ).AsSpan().SequenceEqual( png ) ) File.WriteAllBytes( path, png );
				return;
			}
			catch ( Exception e ) when ( attempt < 20 && e is (IOException or UnauthorizedAccessException) ) { Thread.Sleep( 250 ); }
	}

	static uint Crc( byte[] d )
	{
		var c = 0xFFFFFFFFu;
		foreach ( var x in d )
		{
			c ^= x;
			for ( var k = 0; k < 8; k++ ) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
		}
		return c ^ 0xFFFFFFFFu;
	}
}
