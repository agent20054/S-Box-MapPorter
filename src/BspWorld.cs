using System.Numerics;
using System.Text;

namespace MapPorter;

/// <summary>Geometry lumps of a Source BSP: planes, brushes, texinfo, models, tree, faces, displacements.</summary>
sealed class BspWorld
{
	public readonly record struct Plane( Vector3 Normal, float Dist );
	public readonly record struct TexInfo( Vector4 S, Vector4 T, int Flags, int TexData );
	public readonly record struct TexData( string Material, int Width, int Height );
	public readonly record struct BrushSide( int Plane, int TexInfo, int DispInfo, bool Bevel );
	public readonly record struct Brush( int FirstSide, int NumSides, int Contents );
	public readonly record struct Model( Vector3 Mins, Vector3 Maxs, Vector3 Origin, int HeadNode, int FirstFace, int NumFaces );
	public readonly record struct Face( int Plane, int FirstEdge, int NumEdges, int TexInfo, int DispInfo, bool Back = false );
	public readonly record struct DispInfo( Vector3 Start, int VertStart, int Power, int MapFace );
	public readonly record struct DispVert( Vector3 Vec, float Dist, float Alpha );

	public readonly record struct WorldLight( Vector3 Origin, Vector3 Intensity, Vector3 Normal, int Type, float StopDot, float StopDot2, float Exponent, float Radius, float Constant, float Linear, float Quadratic, int Style = 0 );
	public WorldLight[] Lights = [];
	public readonly record struct Overlay( int TexInfo, float U0, float U1, float V0, float V1, Vector3[] UvPoints, Vector3 Origin, Vector3 Normal, Vector3 BasisU );
	public Overlay[] Overlays = [];

	public const int SURF_SKY2D = 0x2, SURF_SKY = 0x4, SURF_WARP = 0x8, SURF_TRANS = 0x10, SURF_TRIGGER = 0x40, SURF_NODRAW = 0x80, SURF_HINT = 0x100, SURF_SKIP = 0x200;
	public const int CONTENTS_SOLID = 0x1, CONTENTS_WINDOW = 0x2, CONTENTS_GRATE = 0x8, CONTENTS_SLIME = 0x10, CONTENTS_WATER = 0x20, CONTENTS_PLAYERCLIP = 0x10000, CONTENTS_MONSTERCLIP = 0x20000, CONTENTS_DETAIL = 0x8000000, CONTENTS_AREAPORTAL = 0x8000, CONTENTS_ORIGIN = 0x1000000;

	public Plane[] Planes = [];
	public TexInfo[] TexInfos = [];
	public TexData[] TexDatas = [];
	public BrushSide[] BrushSides = [];
	public Brush[] Brushes = [];
	public Model[] Models = [];
	public Face[] Faces = [];
	public DispInfo[] DispInfos = [];
	public DispVert[] DispVerts = [];
	public Vector3[] Vertices = [];
	public (int A, int B)[] Edges = [];
	public int[] SurfEdges = [];
	(int Plane, int Child0, int Child1)[] nodes = [];
	(int FirstLeafBrush, int NumLeafBrushes)[] leafs = [];
	int[] leafArea = [];
	int[] leafCluster = [];
	int[] leafFlags = [];
	byte[] vis = [];
	int numClusters;
	readonly Dictionary<int, byte[]> pvsCache = [];
	List<int>?[] faceLeaves = [];
	int[] leafContents = [];
	ushort[] leafBrushes = [];

	public BspWorld( Bsp bsp )
	{
		static float F( byte[] b, int o ) => BitConverter.ToSingle( b, o );
		static Vector3 V( byte[] b, int o ) => new( F( b, o ), F( b, o + 4 ), F( b, o + 8 ) );

		var b = bsp.Lump( 1 );
		Planes = new Plane[b.Length / 20];
		for ( var i = 0; i < Planes.Length; i++ ) Planes[i] = new( V( b, i * 20 ), F( b, i * 20 + 12 ) );

		var strings = bsp.Lump( 43 );
		var table = bsp.Lump( 44 );
		string Str( int id )
		{
			var ofs = BitConverter.ToInt32( table, id * 4 );
			var end = Array.IndexOf( strings, (byte)0, ofs );
			return Encoding.UTF8.GetString( strings, ofs, (end < 0 ? strings.Length : end) - ofs );
		}
		b = bsp.Lump( 2 );
		TexDatas = new TexData[b.Length / 32];
		for ( var i = 0; i < TexDatas.Length; i++ )
			TexDatas[i] = new( Paths.Norm( Str( BitConverter.ToInt32( b, i * 32 + 12 ) ) ), BitConverter.ToInt32( b, i * 32 + 16 ), BitConverter.ToInt32( b, i * 32 + 20 ) );

		b = bsp.Lump( 6 );
		TexInfos = new TexInfo[b.Length / 72];
		for ( var i = 0; i < TexInfos.Length; i++ )
		{
			var o = i * 72;
			TexInfos[i] = new( new Vector4( V( b, o ), F( b, o + 12 ) ), new Vector4( V( b, o + 16 ), F( b, o + 28 ) ), BitConverter.ToInt32( b, o + 64 ), BitConverter.ToInt32( b, o + 68 ) );
		}

		b = bsp.Lump( 19 );
		BrushSides = new BrushSide[b.Length / 8];
		for ( var i = 0; i < BrushSides.Length; i++ )
		{
			var o = i * 8;
			BrushSides[i] = new( BitConverter.ToUInt16( b, o ), BitConverter.ToInt16( b, o + 2 ), BitConverter.ToInt16( b, o + 4 ),
				bsp.Version >= 20 ? b[o + 6] != 0 : BitConverter.ToInt16( b, o + 6 ) != 0 );
		}
		b = bsp.Lump( 18 );
		Brushes = new Brush[b.Length / 12];
		for ( var i = 0; i < Brushes.Length; i++ ) Brushes[i] = new( BitConverter.ToInt32( b, i * 12 ), BitConverter.ToInt32( b, i * 12 + 4 ), BitConverter.ToInt32( b, i * 12 + 8 ) );

		b = bsp.Lump( 45 );
		Overlays = new Overlay[b.Length / 352];
		for ( var i = 0; i < Overlays.Length; i++ )
		{
			var o = i * 352;
			Vector3 OV( int a ) => new( BitConverter.ToSingle( b, a ), BitConverter.ToSingle( b, a + 4 ), BitConverter.ToSingle( b, a + 8 ) );
			var uv = new Vector3[4];
			for ( var k = 0; k < 4; k++ ) uv[k] = OV( o + 280 + k * 12 );
			Overlays[i] = new Overlay( BitConverter.ToInt16( b, o + 4 ),
				BitConverter.ToSingle( b, o + 264 ), BitConverter.ToSingle( b, o + 268 ), BitConverter.ToSingle( b, o + 272 ), BitConverter.ToSingle( b, o + 276 ),
				uv, OV( o + 328 ), OV( o + 340 ), new Vector3( uv[0].Z, uv[1].Z, uv[2].Z ) );
		}
		b = bsp.Lump( 14 );
		Models = new Model[b.Length / 48];
		for ( var i = 0; i < Models.Length; i++ )
		{
			var o = i * 48;
			Models[i] = new( V( b, o ), V( b, o + 12 ), V( b, o + 24 ), BitConverter.ToInt32( b, o + 36 ), BitConverter.ToInt32( b, o + 40 ), BitConverter.ToInt32( b, o + 44 ) );
		}

		b = bsp.Lump( 5 );
		nodes = new (int, int, int)[b.Length / 32];
		for ( var i = 0; i < nodes.Length; i++ ) nodes[i] = (BitConverter.ToInt32( b, i * 32 ), BitConverter.ToInt32( b, i * 32 + 4 ), BitConverter.ToInt32( b, i * 32 + 8 ));

		b = bsp.Lump( 10 );
		var leafVersion = bsp.LumpVersion( 10 );
		var leafSize = leafVersion == 0 ? 56 : 32;
		leafs = new (int, int)[b.Length / leafSize];
		for ( var i = 0; i < leafs.Length; i++ ) leafs[i] = (BitConverter.ToUInt16( b, i * leafSize + 24 ), BitConverter.ToUInt16( b, i * leafSize + 26 ));
		leafArea = new int[leafs.Length];
		leafContents = new int[leafs.Length];
		for ( var i = 0; i < leafs.Length; i++ ) { leafArea[i] = BitConverter.ToUInt16( b, i * leafSize + 6 ) & 0x1FF; leafContents[i] = BitConverter.ToInt32( b, i * leafSize ); }
		leafFlags = new int[leafs.Length];
		for ( var i = 0; i < leafs.Length; i++ ) leafFlags[i] = BitConverter.ToUInt16( b, i * leafSize + 6 ) >> 9;
		leafCluster = new int[leafs.Length];
		for ( var i = 0; i < leafs.Length; i++ ) leafCluster[i] = BitConverter.ToInt16( b, i * leafSize + 4 );
		vis = bsp.Lump( 4 );
		numClusters = vis.Length >= 4 ? BitConverter.ToInt32( vis, 0 ) : 0;

		b = bsp.Lump( 17 );
		leafBrushes = new ushort[b.Length / 2];
		for ( var i = 0; i < leafBrushes.Length; i++ ) leafBrushes[i] = BitConverter.ToUInt16( b, i * 2 );

		b = bsp.Lump( 7 );
		Faces = new Face[b.Length / 56];
		for ( var i = 0; i < Faces.Length; i++ )
		{
			var o = i * 56;
			Faces[i] = new( BitConverter.ToUInt16( b, o ), BitConverter.ToInt32( b, o + 4 ), BitConverter.ToInt16( b, o + 8 ), BitConverter.ToInt16( b, o + 10 ), BitConverter.ToInt16( b, o + 12 ), b[o + 2] != 0 );
		}
		// the leaves each face is in (dleaf_t's list of faces, lump 16)
		faceLeaves = new List<int>?[Faces.Length];
		var leafData = bsp.Lump( 10 ); var leafFaces = bsp.Lump( 16 );
		for ( var i = 0; i < leafs.Length; i++ )
		{
			int first = BitConverter.ToUInt16( leafData, i * leafSize + 20 ), count = BitConverter.ToUInt16( leafData, i * leafSize + 22 );
			if ( leafCluster[i] < 0 ) continue;
			for ( var k = first; k < first + count && k * 2 + 2 <= leafFaces.Length; k++ )
			{
				var f = BitConverter.ToUInt16( leafFaces, k * 2 );
				if ( f < Faces.Length ) (faceLeaves[f] ??= []).Add( i );
			}
		}
		b = bsp.Lump( 3 );
		Vertices = new Vector3[b.Length / 12];
		for ( var i = 0; i < Vertices.Length; i++ ) Vertices[i] = V( b, i * 12 );
		b = bsp.Lump( 12 );
		Edges = new (int, int)[b.Length / 4];
		for ( var i = 0; i < Edges.Length; i++ ) Edges[i] = (BitConverter.ToUInt16( b, i * 4 ), BitConverter.ToUInt16( b, i * 4 + 2 ));
		b = bsp.Lump( 13 );
		SurfEdges = new int[b.Length / 4];
		for ( var i = 0; i < SurfEdges.Length; i++ ) SurfEdges[i] = BitConverter.ToInt32( b, i * 4 );

		// compiled lights (vbsp strips unnamed light entities from the entity lump; vrad keeps them here). HDR first.
		Lights = ReadLights( bsp, 54 );
		if ( Lights.Length == 0 ) Lights = ReadLights( bsp, 15 );

		b = bsp.Lump( 26 );
		DispInfos = new DispInfo[b.Length / 176];
		for ( var i = 0; i < DispInfos.Length; i++ )
		{
			var o = i * 176;
			DispInfos[i] = new( V( b, o ), BitConverter.ToInt32( b, o + 12 ), BitConverter.ToInt32( b, o + 20 ), BitConverter.ToUInt16( b, o + 36 ) );
		}
		b = bsp.Lump( 33 );
		DispVerts = new DispVert[b.Length / 20];
		for ( var i = 0; i < DispVerts.Length; i++ ) DispVerts[i] = new( V( b, i * 20 ), F( b, i * 20 + 12 ), F( b, i * 20 + 16 ) );
	}

	/// <summary>The compiled lights of one lighting space: lump 54 (HDR) or 15 (LDR).</summary>
	public static WorldLight[] ReadLights( Bsp bsp, int lump )
	{
		static float F( byte[] b, int o ) => BitConverter.ToSingle( b, o );
		static Vector3 V( byte[] b, int o ) => new( F( b, o ), F( b, o + 4 ), F( b, o + 8 ) );
		var b = bsp.Lump( lump );
		if ( b.Length == 0 ) return [];
		var size = bsp.LumpVersion( lump ) == 0 ? 88 : 100;
		var off = size == 88 ? 36 : 48;
		var lights = new WorldLight[b.Length / size];
		for ( var i = 0; i < lights.Length; i++ )
		{
			var o = i * size;
			lights[i] = new( V( b, o ), V( b, o + 12 ), V( b, o + 24 ), BitConverter.ToInt32( b, o + off + 4 ), F( b, o + off + 12 ), F( b, o + off + 16 ),
				F( b, o + off + 20 ), F( b, o + off + 24 ), F( b, o + off + 28 ), F( b, o + off + 32 ), F( b, o + off + 36 ), BitConverter.ToInt32( b, o + off + 8 ) );
		}
		return lights;
	}

	/// <summary>The world leaf that contains a point.</summary>
	public int LeafAt( Vector3 p )
	{
		var n = Models.Length > 0 ? Models[0].HeadNode : 0;
		for ( var guard = 0; n >= 0 && guard < 10000; guard++ )
		{
			if ( n >= nodes.Length ) return -1;
			var pl = Planes[nodes[n].Plane];
			n = Vector3.Dot( pl.Normal, p ) - pl.Dist >= 0 ? nodes[n].Child0 : nodes[n].Child1;
		}
		return -1 - n;
	}

	/// <summary>How far along a→b (0..1) the line first enters solid world (opaque brushes, func_detail included); 1 when clear.</summary>
	public float TraceSolid( Vector3 a, Vector3 b ) => Models.Length == 0 ? 1 : Trace( Models[0].HeadNode, 0, 1, a, b );

	float Trace( int node, float f1, float f2, Vector3 p1, Vector3 p2 )
	{
		if ( node < 0 )
		{
			var leaf = -1 - node;
			return leaf < leafContents.Length && (leafContents[leaf] & CONTENTS_SOLID) != 0 ? f1 : 1;
		}
		if ( node >= nodes.Length ) return 1;
		var pl = Planes[nodes[node].Plane];
		float d1 = Vector3.Dot( pl.Normal, p1 ) - pl.Dist, d2 = Vector3.Dot( pl.Normal, p2 ) - pl.Dist;
		if ( d1 >= 0 && d2 >= 0 ) return Trace( nodes[node].Child0, f1, f2, p1, p2 );
		if ( d1 < 0 && d2 < 0 ) return Trace( nodes[node].Child1, f1, f2, p1, p2 );
		var frac = d1 / (d1 - d2);
		var mid = p1 + (p2 - p1) * frac;
		var fm = f1 + (f2 - f1) * frac;
		int near = d1 >= 0 ? nodes[node].Child0 : nodes[node].Child1, far = d1 >= 0 ? nodes[node].Child1 : nodes[node].Child0;
		var r = Trace( near, f1, fm, p1, mid );
		return r < 1 ? r : Trace( far, fm, f2, mid, p2 );
	}

	/// <summary>Whether a ray from p along dir reaches the sky (the brush it hits has a sky side facing it), as the
	/// engine tests the sun (emit_skylight) for models.</summary>
	public bool SeesSky( Vector3 p, Vector3 dir )
	{
		var end = p + dir * 65536;
		var f = TraceSolid( p, end );
		if ( f >= 1 ) return false;
		var hit = p + (end - p) * f;
		var inside = hit + dir * 0.5f;
		var leaf = LeafAt( inside );
		if ( leaf < 0 || leaf >= leafs.Length ) return false;
		var (first, count) = leafs[leaf];
		var best = float.MaxValue; var sky = false;
		for ( var i = 0; i < count; i++ )
		{
			var br = Brushes[leafBrushes[first + i]];
			var inBrush = true; var entry = float.MaxValue; var entrySky = false;
			for ( var k = 0; k < br.NumSides && inBrush; k++ )
			{
				var side = BrushSides[br.FirstSide + k];
				var pl = Planes[side.Plane];
				var d = Vector3.Dot( pl.Normal, inside ) - pl.Dist;
				if ( d > 0.1f ) inBrush = false;
				// the side the ray came in through faces against it and is nearest the hit
				else if ( Vector3.Dot( pl.Normal, dir ) < 0 && -d < entry )
				{
					entry = -d;
					var ti = side.TexInfo;
					entrySky = ti >= 0 && ti < TexInfos.Length && (TexInfos[ti].Flags & (SURF_SKY | SURF_SKY2D)) != 0;
				}
			}
			if ( inBrush && entry < best ) { best = entry; sky = entrySky; }
		}
		return sky;
	}

	/// <summary>p, or the nearest open spot next to it when p is inside solid world (a model sunk into a wall).</summary>
	public Vector3 OpenNear( Vector3 p )
	{
		if ( AreaAt( p ) >= 0 ) return p;
		for ( var step = 8; step <= 96; step += 8 )
			foreach ( var off in new[] { Vector3.UnitZ, Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, -Vector3.UnitZ } )
				if ( AreaAt( p + off * step ) >= 0 ) return p + off * step;
		return p;
	}

	/// <summary>What Source needs at run time to tell which areas a player can see into: the BSP tree (node planes and
	/// children), each leaf's area, and the areaportals between areas (key, the two areas, the portal's bounds).
	/// Areaportals open and close with their doors; an entity is drawn only for players whose area connects to its own.</summary>
	public string VisText( Bsp bsp, IEnumerable<(string Name, IEnumerable<int> Clusters)> drawn )
	{
		var sb = new StringBuilder();
		var inv = System.Globalization.CultureInfo.InvariantCulture;
		string G( float f ) => f.ToString( "R", inv );
		sb.Append( "mapporter-vis 2\n" );
		sb.Append( "nodes " ).Append( nodes.Length ).Append( '\n' );
		foreach ( var (pl, c0, c1) in nodes )
		{
			var p = Planes[pl];
			sb.Append( G( p.Normal.X ) ).Append( ' ' ).Append( G( p.Normal.Y ) ).Append( ' ' ).Append( G( p.Normal.Z ) ).Append( ' ' ).Append( G( p.Dist ) )
				.Append( ' ' ).Append( c0 ).Append( ' ' ).Append( c1 ).Append( '\n' );
		}
		sb.Append( "leaves " ).Append( leafArea.Length ).Append( '\n' );
		for ( var i = 0; i < leafArea.Length; i++ ) sb.Append( (leafContents[i] & CONTENTS_SOLID) != 0 ? 0 : leafArea[i] ).Append( (i % 64 == 63 || i == leafArea.Length - 1) ? '\n' : ' ' );
		// dareas (lump 20) list each area's portals (dareaportal_t, lump 21: key, other area, clip verts in lump 41)
		var areas = bsp.Lump( 20 ); var aps = bsp.Lump( 21 ); var cv = bsp.Lump( 41 );
		var lines = new List<string>();
		for ( var a = 0; a < areas.Length / 8; a++ )
		{
			int n = BitConverter.ToInt32( areas, a * 8 ), first = BitConverter.ToInt32( areas, a * 8 + 4 );
			for ( var j = 0; j < n; j++ )
			{
				var o = (first + j) * 12;
				int key = BitConverter.ToUInt16( aps, o ), other = BitConverter.ToUInt16( aps, o + 2 ), fv = BitConverter.ToUInt16( aps, o + 4 ), nv = BitConverter.ToUInt16( aps, o + 6 );
				if ( other < a ) continue; // each portal is listed from both sides
				var mn = new Vector3( float.MaxValue ); var mx = new Vector3( float.MinValue );
				for ( var k = 0; k < nv; k++ )
				{
					var v = new Vector3( BitConverter.ToSingle( cv, (fv + k) * 12 ), BitConverter.ToSingle( cv, (fv + k) * 12 + 4 ), BitConverter.ToSingle( cv, (fv + k) * 12 + 8 ) );
					mn = Vector3.Min( mn, v ); mx = Vector3.Max( mx, v );
				}
				if ( nv == 0 ) { mn = mx = Vector3.Zero; }
				lines.Add( $"{key} {a} {other} {G( mn.X )} {G( mn.Y )} {G( mn.Z )} {G( mx.X )} {G( mx.Y )} {G( mx.Z )}" );
			}
		}
		sb.Append( "portals " ).Append( lines.Count ).Append( '\n' );
		foreach ( var l in lines ) sb.Append( l ).Append( '\n' );
		// what vvis found: each leaf's cluster, and the clusters that can be seen from each cluster (lump 4 as it is)
		sb.Append( "clusters " ).Append( numClusters ).Append( '\n' );
		for ( var i = 0; i < leafCluster.Length; i++ ) sb.Append( (leafContents[i] & CONTENTS_SOLID) != 0 ? -1 : leafCluster[i] ).Append( (i % 64 == 63 || i == leafCluster.Length - 1) ? '\n' : ' ' );
		sb.Append( numClusters > 0 ? Convert.ToBase64String( vis ) : "" ).Append( '\n' );
		// the parts of the world the engine draws only when one of their clusters is visible
		var parts = drawn.Select( d => d.Name + " " + string.Join( ' ', d.Clusters.Where( c => c >= 0 ).Distinct().Order() ) ).ToList();
		sb.Append( "drawn " ).Append( parts.Count ).Append( '\n' );
		foreach ( var l in parts ) sb.Append( l ).Append( '\n' );
		return sb.ToString();
	}

	/// <summary>The vis clusters a face is in.</summary>
	public IEnumerable<int> FaceClusters( int face ) => face >= 0 && face < faceLeaves.Length && faceLeaves[face] is { } l ? l.Select( i => leafCluster[i] ) : [];

	/// <summary>The vis area a face is in, or -1.</summary>
	public int FaceArea( int face ) => face >= 0 && face < faceLeaves.Length && faceLeaves[face] is { Count: > 0 } l ? leafArea[l[0]] : -1;

	public int LeafCluster( int leaf ) => leaf >= 0 && leaf < leafCluster.Length ? leafCluster[leaf] : -1;

	/// <summary>The vis clusters a box touches (the engine puts a displacement in every leaf its box reaches).</summary>
	public List<int> BoxClusters( Vector3 mins, Vector3 maxs )
	{
		var found = new List<int>();
		void Walk( int n )
		{
			while ( n >= 0 )
			{
				var (pl, c0, c1) = nodes[n];
				var p = Planes[pl];
				var centre = Vector3.Dot( p.Normal, (mins + maxs) / 2 ) - p.Dist;
				var reach = Vector3.Dot( Vector3.Abs( p.Normal ), (maxs - mins) / 2 );
				if ( centre - reach >= 0 ) n = c0;
				else if ( centre + reach < 0 ) n = c1;
				else { Walk( c0 ); n = c1; }
			}
			if ( leafCluster[-1 - n] >= 0 ) found.Add( leafCluster[-1 - n] );
		}
		if ( nodes.Length > 0 ) Walk( 0 );
		return found;
	}

	/// <summary>The vis area of a point (the 3D skybox is its own area), or -1.</summary>
	public int AreaAt( Vector3 p )
	{
		var l = LeafAt( p );
		return l >= 0 && l < leafArea.Length && (leafContents[l] & CONTENTS_SOLID) == 0 ? leafArea[l] : -1;
	}

	/// <summary>Whether vbsp marked the open leaf at a point as seeing the 3D skybox (LEAF_FLAGS_SKY): from there the
	/// skybox shows through sky faces. False in solid.</summary>
	public bool SeesSky( Vector3 p )
	{
		var l = LeafAt( p );
		return l >= 0 && l < leafFlags.Length && (leafContents[l] & CONTENTS_SOLID) == 0 && (leafFlags[l] & 1) != 0;
	}

	/// <summary>The vis cluster of a point in open space, or -1 (solid, or no vis data).</summary>
	public int ClusterAt( Vector3 p )
	{
		var l = LeafAt( p );
		return l >= 0 && l < leafCluster.Length && (leafContents[l] & CONTENTS_SOLID) == 0 ? leafCluster[l] : -1;
	}

	/// <summary>Whether vbsp/vvis found cluster b potentially visible from cluster a (Source's PVS). True without vis data.</summary>
	public bool ClusterSees( int a, int b )
	{
		if ( numClusters == 0 || a < 0 || b < 0 || a >= numClusters || b >= numClusters ) return true;
		if ( !pvsCache.TryGetValue( a, out var row ) )
		{
			row = new byte[(numClusters + 7) / 8];
			var i = BitConverter.ToInt32( vis, 4 + a * 8 );
			for ( var o = 0; o < row.Length && i < vis.Length; )
			{
				var v = vis[i++];
				if ( v == 0 ) { if ( i < vis.Length ) o += vis[i++]; }
				else row[o++] = v;
			}
			pvsCache[a] = row;
		}
		return (row[b >> 3] >> (b & 7) & 1) != 0;
	}

	/// <summary>Brushes that touch an open leaf of the given area.</summary>
	public HashSet<int> AreaBrushes( int area )
	{
		var set = new HashSet<int>();
		for ( var l = 0; l < leafs.Length; l++ )
		{
			if ( leafArea[l] != area || (leafContents[l] & CONTENTS_SOLID) != 0 ) continue;
			var (first, count) = leafs[l];
			for ( var i = 0; i < count; i++ ) set.Add( leafBrushes[first + i] );
		}
		return set;
	}

	/// <summary>Every brush reachable from a model's head node (model 0 = the world).</summary>
	public List<int> ModelBrushes( int model )
	{
		var seen = new HashSet<int>();
		var stack = new Stack<int>();
		stack.Push( Models[model].HeadNode );
		while ( stack.Count > 0 )
		{
			var n = stack.Pop();
			if ( n < 0 )
			{
				var leaf = -1 - n;
				if ( leaf >= leafs.Length ) continue;
				var (first, count) = leafs[leaf];
				for ( var i = 0; i < count; i++ ) seen.Add( leafBrushes[first + i] );
				continue;
			}
			if ( n >= nodes.Length ) continue;
			stack.Push( nodes[n].Child0 );
			stack.Push( nodes[n].Child1 );
		}
		var list = seen.ToList();
		list.Sort();
		return list;
	}

	public string MaterialOf( int texInfo ) => texInfo >= 0 && texInfo < TexInfos.Length && TexInfos[texInfo].TexData >= 0 && TexInfos[texInfo].TexData < TexDatas.Length
		? TexDatas[TexInfos[texInfo].TexData].Material : "tools/toolsnodraw";

	public List<Vector3> FaceVertices( int face )
	{
		var f = Faces[face];
		var list = new List<Vector3>( f.NumEdges );
		for ( var i = 0; i < f.NumEdges; i++ )
		{
			var se = SurfEdges[f.FirstEdge + i];
			list.Add( Vertices[se >= 0 ? Edges[se].A : Edges[-se].B] );
		}
		return list;
	}
}
