using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json.Nodes;

namespace MapPorter;

/// <summary>One polygon of a mesh: corners in counter-clockwise order seen from the front.</summary>
sealed class Poly
{
	public required List<Vector3> Points;
	public required string Material;          // source material name, e.g. "concrete/concretewall043a"
	public required Vector3 UAxis, VAxis;
	public required Vector2 Scale, Offset;     // texels = dot(axis, p) / scale + offset
	public required int TexWidth, TexHeight;
	public List<Vector3>? UvPoints;            // positions used for uv (displacements use the undisplaced grid)
	public List<float>? Alphas;                 // displacement blend alpha per corner (0..255)
	public int PlaneIndex = -1;
	public List<Vector3>? LightGrid;           // displacements: GMod lightmap position as (u, v) across the grid, 0..1
	public int LightFace = -1;                  // the .bsp face whose baked lightmap lights this polygon
	public List<Vector3>? LightPoints;         // decals and overlays: where on LightFace each corner takes its light
	public Vector3 Center => Points.Aggregate( Vector3.Zero, ( a, b ) => a + b ) / Math.Max( 1, Points.Count );
}

/// <summary>Builds s&box PolygonMesh JSON (the verbose MeshComponent format s&box ships in its benchmark scenes).</summary>
sealed class MeshBuilder
{
	readonly List<Vector3> verts = [];
	readonly List<(int Face, List<int> Corners)> faces = [];
	readonly List<Poly> polys = [];

	const float WeldTol = 0.05f, Cell = 0.125f;
	static (long, long, long) Key( Vector3 p ) => ((long)MathF.Floor( p.X / Cell ), (long)MathF.Floor( p.Y / Cell ), (long)MathF.Floor( p.Z / Cell ));
	readonly Dictionary<(long, long, long), List<int>> cells = [];

	int Vertex( Vector3 p, bool shared )
	{
		if ( !shared ) { verts.Add( p ); return verts.Count - 1; }
		var (kx, ky, kz) = Key( p );
		for ( var dx = -1; dx <= 1; dx++ ) for ( var dy = -1; dy <= 1; dy++ ) for ( var dz = -1; dz <= 1; dz++ )
			if ( cells.TryGetValue( (kx + dx, ky + dy, kz + dz), out var list ) )
				foreach ( var i in list ) if ( Vector3.Distance( verts[i], p ) <= WeldTol ) return i;
		verts.Add( p );
		var k = (kx, ky, kz);
		if ( !cells.TryGetValue( k, out var l ) ) cells[k] = l = [];
		l.Add( verts.Count - 1 );
		return verts.Count - 1;
	}

	readonly HashSet<(int, int)> directed = [];

	/// <summary>Every polygon keeps its own corners (no welding): safe for compiled faces, which meet at T-junctions.</summary>
	public bool Separate;

	/// <summary>Split every polygon into triangles (a fan), so s&box's lightmap unwrap of the mesh can be reproduced exactly.</summary>
	public bool Triangulate;

	public void Add( Poly poly )
	{
		if ( Separate ) RemoveCollinear( poly );
		if ( poly.Points.Count < 3 ) return;
		if ( Triangulate && poly.Points.Count > 3 )
		{
			for ( var i = 1; i + 1 < poly.Points.Count; i++ )
			{
				int[] k = [0, i, i + 1];
				Add( new Poly
				{
					Points = k.Select( j => poly.Points[j] ).ToList(), UvPoints = poly.UvPoints is null ? null : k.Select( j => poly.UvPoints[j] ).ToList(), LightGrid = poly.LightGrid is null ? null : k.Select( j => poly.LightGrid[j] ).ToList(), LightPoints = poly.LightPoints is null ? null : k.Select( j => poly.LightPoints[j] ).ToList(),
					Alphas = poly.Alphas is null ? null : k.Select( j => poly.Alphas[j] ).ToList(),
					Material = poly.Material, UAxis = poly.UAxis, VAxis = poly.VAxis, Scale = poly.Scale, Offset = poly.Offset,
					TexWidth = poly.TexWidth, TexHeight = poly.TexHeight, PlaneIndex = poly.PlaneIndex, LightFace = poly.LightFace
				} );
			}
			return;
		}
		var idx = poly.Points.Select( p => Vertex( p, !Separate ) ).ToList();
		// drop repeated corners
		for ( var i = idx.Count - 1; i >= 0 && idx.Count > 0; i-- )
			if ( idx[i] == idx[(i + 1) % idx.Count] ) { idx.RemoveAt( i ); poly.Points.RemoveAt( i ); poly.UvPoints?.RemoveAt( i ); poly.LightGrid?.RemoveAt( i ); poly.Alphas?.RemoveAt( i ); }
		if ( idx.Count < 3 ) return;
		// an edge already used in this direction (non-manifold): give this face its own vertices
		var clash = false;
		for ( var i = 0; i < idx.Count; i++ ) if ( directed.Contains( (idx[i], idx[(i + 1) % idx.Count]) ) ) clash = true;
		if ( clash ) idx = poly.Points.Select( p => Vertex( p, false ) ).ToList();
		for ( var i = 0; i < idx.Count; i++ ) directed.Add( (idx[i], idx[(i + 1) % idx.Count]) );
		faces.Add( (polys.Count, idx) );
		polys.Add( poly );
	}

	static void RemoveCollinear( Poly poly )
	{
		var pts = poly.Points;
		for ( var guard = 0; guard < 64 && pts.Count > 3; guard++ )
		{
			var removed = false;
			for ( var i = 0; i < pts.Count && pts.Count > 3; i++ )
			{
				var a = pts[(i + pts.Count - 1) % pts.Count]; var b = pts[i]; var c = pts[(i + 1) % pts.Count];
				var ab = b - a; var bc = c - b;
				if ( ab.Length() < 0.01f || Vector3.Cross( ab, bc ).Length() <= 0.002f * ab.Length() * bc.Length() )
				{
					pts.RemoveAt( i ); poly.UvPoints?.RemoveAt( i ); poly.LightGrid?.RemoveAt( i ); poly.Alphas?.RemoveAt( i );
					removed = true; break;
				}
			}
			if ( !removed ) break;
		}
		// a sliver with (almost) no area is dropped
		if ( pts.Count >= 3 )
		{
			var n = Vector3.Zero;
			for ( var i = 1; i + 1 < pts.Count; i++ ) n += Vector3.Cross( pts[i] - pts[0], pts[i + 1] - pts[0] );
			if ( n.Length() < 0.05f ) pts.Clear();
		}
	}

	public bool IsEmpty => faces.Count == 0;

	/// <summary>False when some vertex joins faces that don't connect around it (a "bowtie"), which s&box's mesh loader can hang on.</summary>
	public bool IsManifold()
	{
		// for each vertex, link the faces around it through the edges they share; more than one group means non-manifold
		var around = new Dictionary<int, List<(int Prev, int Next)>>();
		foreach ( var (_, c) in faces )
			for ( var i = 0; i < c.Count; i++ )
			{
				var v = c[i];
				if ( !around.TryGetValue( v, out var l ) ) around[v] = l = [];
				l.Add( (c[(i + c.Count - 1) % c.Count], c[(i + 1) % c.Count]) );
			}
		foreach ( var (_, corners) in around )
		{
			if ( corners.Count < 2 ) continue;
			var parent = Enumerable.Range( 0, corners.Count ).ToArray();
			int Find( int x ) { while ( parent[x] != x ) x = parent[x] = parent[parent[x]]; return x; }
			for ( var a = 0; a < corners.Count; a++ )
				for ( var b = 0; b < corners.Count; b++ )
					if ( a != b && corners[a].Next == corners[b].Prev ) parent[Find( a )] = Find( b );
			var root = Find( 0 );
			for ( var a = 1; a < corners.Count; a++ ) if ( Find( a ) != root ) return false;
		}
		return true;
	}

	/// <summary>The triangles as s&box reads them back: mesh-local corners parsed from the written text, starting at the
	/// vertex the face's first half-edge points to, and the positions GMod's lightmap is sampled at.</summary>
	public List<LightTriangle> LightTriangles( Vector3 origin )
	{
		var r = new List<LightTriangle>( faces.Count );
		Vector3 Local( int v )
		{
			var parts = V3( verts[v] - origin ).Split( ',' );
			return new Vector3( float.Parse( parts[0], CultureInfo.InvariantCulture ), float.Parse( parts[1], CultureInfo.InvariantCulture ), float.Parse( parts[2], CultureInfo.InvariantCulture ) );
		}
		foreach ( var (fi, c) in faces )
		{
			var p = polys[fi];
			var lp = p.LightGrid ?? p.LightPoints ?? p.UvPoints ?? p.Points;
			if ( c.Count != 3 ) { r.Add( new LightTriangle( default, default, default, default, default, default, -1 ) ); continue; }
			// s&box unwraps the triangle from its corners in this order (checked against a world-space test pattern in s&box)
			r.Add( new LightTriangle( Local( c[0] ), Local( c[1] ), Local( c[2] ), lp[0], lp[1], lp[2], p.LightFace, p.LightGrid is not null ) );
		}
		return r;
	}

	public Vector3 Center()
	{
		var min = new Vector3( float.MaxValue ); var max = new Vector3( float.MinValue );
		foreach ( var v in verts ) { min = Vector3.Min( min, v ); max = Vector3.Max( max, v ); }
		return (min + max) / 2;
	}

	static string F( float v ) => (MathF.Abs( v ) < 1e-6f ? 0 : v).ToString( "0.######", CultureInfo.InvariantCulture );
	static string V3( Vector3 v ) => $"{F( v.X )},{F( v.Y )},{F( v.Z )}";
	static string V2( Vector2 v ) => $"{F( v.X )},{F( v.Y )}";

	/// <summary>The mesh JSON with positions relative to <paramref name="origin"/>. materialPath maps a source material to its .vmat.</summary>
	public JsonObject ToJson( Vector3 origin, Func<string, string> materialPath )
	{
		// half-edges in twin pairs (2k, 2k+1), like the meshes s&box writes
		var heTo = new List<int>(); var heFace = new List<int>(); var heNext = new List<int>();
		var heCorner = new List<(int Face, int Corner)>();
		var pairOf = new Dictionary<(int, int), int>();
		int HalfEdge( int a, int b )
		{
			if ( pairOf.TryGetValue( (a, b), out var h ) ) return h;
			h = heTo.Count;
			heTo.Add( b ); heFace.Add( -1 ); heNext.Add( -1 ); heCorner.Add( (-1, -1) );
			heTo.Add( a ); heFace.Add( -1 ); heNext.Add( -1 ); heCorner.Add( (-1, -1) );
			pairOf[(a, b)] = h; pairOf[(b, a)] = h + 1;
			return h;
		}
		var faceEdge = new int[faces.Count];
		for ( var f = 0; f < faces.Count; f++ )
		{
			var c = faces[f].Corners;
			var hs = new int[c.Count];
			for ( var i = 0; i < c.Count; i++ )
			{
				hs[i] = HalfEdge( c[i], c[(i + 1) % c.Count] );
				heFace[hs[i]] = f;
				heCorner[hs[i]] = (f, (i + 1) % c.Count);
			}
			for ( var i = 0; i < c.Count; i++ ) heNext[hs[i]] = hs[(i + 1) % c.Count];
			faceEdge[f] = hs[0];
		}
		// boundary loops: a boundary half-edge a->b continues with the boundary half-edge leaving b
		var boundaryFrom = new Dictionary<int, int>();
		for ( var h = 0; h < heTo.Count; h++ )
			if ( heFace[h] < 0 ) boundaryFrom.TryAdd( heTo[h ^ 1], h );
		for ( var h = 0; h < heTo.Count; h++ )
			if ( heFace[h] < 0 ) heNext[h] = boundaryFrom.GetValueOrDefault( heTo[h], h );
		var vertEdge = new int[verts.Count];
		Array.Fill( vertEdge, -1 );
		for ( var h = 0; h < heTo.Count; h++ )
		{
			var from = heTo[h ^ 1];
			if ( vertEdge[from] < 0 || heFace[h] < 0 ) vertEdge[from] = h;
		}

		var ints = new List<int> { verts.Count, heTo.Count, faces.Count };
		ints.AddRange( vertEdge );
		for ( var h = 0; h < heTo.Count; h++ ) { ints.Add( heTo[h] ); ints.Add( h ^ 1 ); ints.Add( heNext[h] ); ints.Add( heFace[h] ); }
		ints.AddRange( faceEdge );
		var raw = new byte[ints.Count * 4];
		Buffer.BlockCopy( ints.ToArray(), 0, raw, 0, raw.Length );
		using var ms = new MemoryStream();
		using ( var gz = new GZipStream( ms, CompressionLevel.Optimal, true ) ) gz.Write( raw );

		var materials = new List<string>();
		var matIndex = new Dictionary<string, int>();
		var texCoords = new JsonArray(); var uAxes = new JsonArray(); var vAxes = new JsonArray();
		var scales = new JsonArray(); var offsets = new JsonArray(); var matIdx = new JsonArray(); var edgeFlags = new JsonArray();
		for ( var h = 0; h < heTo.Count; h++ )
		{
			var (f, corner) = heCorner[h];
			if ( f < 0 ) texCoords.Add( (JsonNode?)"0,0" );
			else
			{
				var p = polys[faces[f].Face];
				var pos = (p.UvPoints ?? p.Points)[corner];
				var u = (Vector3.Dot( p.UAxis, pos ) / p.Scale.X + p.Offset.X) / Math.Max( 1, p.TexWidth );
				var v = (Vector3.Dot( p.VAxis, pos ) / p.Scale.Y + p.Offset.Y) / Math.Max( 1, p.TexHeight );
				texCoords.Add( (JsonNode?)V2( new Vector2( u, v ) ) );
			}
			edgeFlags.Add( (JsonNode?)0 );
		}
		foreach ( var (fi, _) in faces )
		{
			var p = polys[fi];
			var path = materialPath( p.Material );
			if ( !matIndex.TryGetValue( path, out var mi ) ) { matIndex[path] = mi = materials.Count; materials.Add( path ); }
			matIdx.Add( (JsonNode?)mi );
			uAxes.Add( (JsonNode?)V3( p.UAxis ) ); vAxes.Add( (JsonNode?)V3( p.VAxis ) );
			scales.Add( (JsonNode?)V2( p.Scale ) );
			// the offset is applied in texels after the axis projection; moving the mesh origin shifts it
			var shift = new Vector2( Vector3.Dot( p.UAxis, origin ) / p.Scale.X, Vector3.Dot( p.VAxis, origin ) / p.Scale.Y );
			offsets.Add( (JsonNode?)V2( p.Offset + shift ) );
		}
		var positions = new JsonArray();
		foreach ( var v in verts ) positions.Add( (JsonNode?)V3( v - origin ) );

		var mesh = new JsonObject
		{
			["Topology"] = Convert.ToBase64String( ms.ToArray() ),
			["Position"] = "0,0,0",
			["Rotation"] = "0,0,0,1",
			["Positions"] = positions,
			["TextureCoord"] = texCoords,
			["TextureUAxis"] = uAxes,
			["TextureVAxis"] = vAxes,
			["TextureScale"] = scales,
			["TextureOffset"] = offsets,
			["MaterialIndex"] = matIdx,
			["EdgeFlags"] = edgeFlags,
			["Materials"] = new JsonArray( materials.Select( m => (JsonNode)m ).ToArray() ),
		};
		if ( polys.Any( p => p.Alphas is not null ) )
		{
			// per-vertex blend weight for two-layer blend materials (WorldVertexTransition)
			var blends = new string[verts.Count];
			Array.Fill( blends, "0,0,0,0" );
			foreach ( var (fi, corners) in faces )
				if ( polys[fi].Alphas is { } a )
					for ( var i = 0; i < corners.Count; i++ ) blends[corners[i]] = $"{Math.Clamp( (int)MathF.Round( a[i] ), 0, 255 )},0,0,0";
			mesh["Blends"] = new JsonArray( blends.Select( b => (JsonNode)b ).ToArray() );
		}
		return mesh;
	}
}

static class BrushGeometry
{
	const float Eps = 0.01f;

	/// <summary>The visible polygons of a convex brush, rebuilt from its planes (like a decompiler does).</summary>
	public static List<Poly> Brush( BspWorld w, int brushIndex, Func<int, bool> keepSide )
	{
		var b = w.Brushes[brushIndex];
		var sides = Enumerable.Range( b.FirstSide, b.NumSides ).Where( s => !w.BrushSides[s].Bevel ).ToList();
		var result = new List<Poly>();
		foreach ( var s in sides )
		{
			var side = w.BrushSides[s];
			var plane = w.Planes[side.Plane];
			var points = BaseWinding( plane );
			foreach ( var o in sides )
			{
				if ( o == s ) continue;
				var op = w.Planes[w.BrushSides[o].Plane];
				if ( Vector3.Dot( op.Normal, plane.Normal ) > 0.9999f && MathF.Abs( op.Dist - plane.Dist ) < Eps ) continue;
				points = Clip( points, op );
				if ( points.Count < 3 ) break;
			}
			if ( points.Count < 3 || !keepSide( s ) ) continue;
			var poly = MakePoly( w, side.TexInfo, points );
			poly.PlaneIndex = side.Plane;
			result.Add( poly );
		}
		return result;
	}

	public static Poly MakePoly( BspWorld w, int texInfo, List<Vector3> points )
	{
		var mat = w.MaterialOf( texInfo );
		Vector3 u = Vector3.UnitX, v = -Vector3.UnitY;
		Vector2 scale = new( 0.25f ), offset = default;
		int tw = 512, th = 512;
		if ( texInfo >= 0 && texInfo < w.TexInfos.Length )
		{
			var ti = w.TexInfos[texInfo];
			var s = new Vector3( ti.S.X, ti.S.Y, ti.S.Z ); var t = new Vector3( ti.T.X, ti.T.Y, ti.T.Z );
			if ( s.Length() > 1e-6f && t.Length() > 1e-6f )
			{
				u = Vector3.Normalize( s ); v = Vector3.Normalize( t );
				scale = new Vector2( 1 / s.Length(), 1 / t.Length() );
				offset = new Vector2( ti.S.W, ti.T.W );
			}
			if ( ti.TexData >= 0 && ti.TexData < w.TexDatas.Length ) { tw = w.TexDatas[ti.TexData].Width; th = w.TexDatas[ti.TexData].Height; }
		}
		return new Poly { Points = points, Material = mat, UAxis = u, VAxis = v, Scale = scale, Offset = offset, TexWidth = tw, TexHeight = th };
	}

	static List<Vector3> BaseWinding( BspWorld.Plane plane )
	{
		var n = plane.Normal;
		var up = MathF.Abs( n.Z ) > 0.9f ? Vector3.UnitX : Vector3.UnitZ;
		var right = Vector3.Normalize( Vector3.Cross( up, n ) );
		up = Vector3.Cross( n, right );
		var org = n * plane.Dist;
		const float size = 131072;
		// counter-clockwise seen from the front (normal side)
		return [org - right * size - up * size, org + right * size - up * size, org + right * size + up * size, org - right * size + up * size];
	}

	/// <summary>Keeps the part of the polygon behind the plane (inside the brush).</summary>
	static List<Vector3> Clip( List<Vector3> pts, BspWorld.Plane plane )
	{
		var outList = new List<Vector3>( pts.Count + 2 );
		for ( var i = 0; i < pts.Count; i++ )
		{
			var a = pts[i]; var b = pts[(i + 1) % pts.Count];
			double da = Vector3.Dot( plane.Normal, a ) - plane.Dist, db = Vector3.Dot( plane.Normal, b ) - plane.Dist;
			if ( da <= Eps ) outList.Add( a );
			if ( (da < -Eps && db > Eps) || (da > Eps && db < -Eps) )
			{
				var t = (float)(da / (da - db));
				outList.Add( a + (b - a) * t );
			}
		}
		// snap near-integer coordinates (Source brushes are on the grid)
		for ( var i = 0; i < outList.Count; i++ )
		{
			var p = outList[i];
			outList[i] = new Vector3( Snap( p.X ), Snap( p.Y ), Snap( p.Z ) );
		}
		return outList;
	}

	static float Snap( float x ) { var r = MathF.Round( x ); return MathF.Abs( x - r ) < 0.01f ? r : x; }

	/// <summary>A displacement as a grid of quads, with blend alpha per corner.</summary>
	public static List<Poly> Displacement( BspWorld w, int dispIndex )
	{
		var d = w.DispInfos[dispIndex];
		var face = w.Faces[d.MapFace];
		var corners = w.FaceVertices( d.MapFace );
		if ( corners.Count != 4 ) return [];
		var start = Enumerable.Range( 0, 4 ).MinBy( i => Vector3.DistanceSquared( corners[i], d.Start ) );
		var c = Enumerable.Range( 0, 4 ).Select( i => corners[(start + i) % 4] ).ToArray();
		var n = (1 << d.Power) + 1;
		var basePos = new Vector3[n * n]; var pos = new Vector3[n * n]; var alpha = new float[n * n];
		for ( var i = 0; i < n; i++ )
		{
			var ti = i / (float)(n - 1);
			var a = Vector3.Lerp( c[0], c[1], ti ); var b = Vector3.Lerp( c[3], c[2], ti );
			for ( var j = 0; j < n; j++ )
			{
				var k = i * n + j;
				basePos[k] = Vector3.Lerp( a, b, j / (float)(n - 1) );
				var dv = w.DispVerts[d.VertStart + k];
				pos[k] = basePos[k] + dv.Vec * dv.Dist;
				alpha[k] = dv.Alpha;
			}
		}
		var template = MakePoly( w, face.TexInfo, [] );
		var planeNormal = w.Planes[face.Plane].Normal;
		var quadNormal = Vector3.Cross( basePos[n] - basePos[0], basePos[1] - basePos[0] );
		var flip = Vector3.Dot( quadNormal, planeNormal ) < 0;
		var result = new List<Poly>();
		for ( var i = 0; i < n - 1; i++ )
			for ( var j = 0; j < n - 1; j++ )
			{
				int[] q = [i * n + j, (i + 1) * n + j, (i + 1) * n + j + 1, i * n + j + 1];
				// Source splits displacement quads along alternating diagonals: start the fan on the other corner every second quad
				if ( ((i + j) & 1) == 1 ) q = [q[1], q[2], q[3], q[0]];
				if ( flip ) Array.Reverse( q );
				result.Add( new Poly
				{
					Points = q.Select( k => pos[k] ).ToList(), UvPoints = q.Select( k => basePos[k] ).ToList(), LightGrid = q.Select( k => new Vector3( (k % n) / (float)(n - 1), (k / n) / (float)(n - 1), 0 ) ).ToList(), Alphas = q.Select( k => alpha[k] ).ToList(),
					Material = template.Material, UAxis = template.UAxis, VAxis = template.VAxis, Scale = template.Scale, Offset = template.Offset,
					TexWidth = template.TexWidth, TexHeight = template.TexHeight, LightFace = d.MapFace
				} );
			}
		return result;
	}
}
