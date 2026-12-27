using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MapPorter;

/// <summary>
/// Writes what a map looks like in GMod as data that s&box draws directly (sbox/MpPrtGmod.csx and mapporter_gmod.shader):
/// the lightmaps vrad made for the world, the light of every vertex of every prop, the env_cubemaps and the textures, all as
/// the game has them. Nothing is estimated or baked again: the shader does with them what Source's own shaders do.
/// </summary>
/// <remarks>
/// The rules come from Valve's Source SDK 2013 (stdshaders: lightmappedgeneric_dx9_helper.cpp, vertexlitgeneric_dx9_helper.cpp)
/// and were checked against screenshots taken in GMod. A static prop has vrad's own vertex light (sp_N.vhv), unless one of its
/// materials has a normal map: the engine then lights it like any other model, by the ambient cube of the leaf at its lighting
/// origin and the four strongest lights there, which shine on each vertex from where they are.
/// </remarks>
sealed class GmodDraw
{
	/// <summary>s&box's Vertex struct (Sandbox.Vertex), byte for byte.</summary>
	[StructLayout( LayoutKind.Sequential, Pack = 1 )]
	struct Vertex
	{
		public Vector3 Position;
		public byte R, G, B, A;
		public Vector3 Normal;
		public Vector4 Uv;
		public Vector4 LightmapUv;
		public Vector4 Tangent;
	}

	sealed record Mesh( Vertex[] Vertices, int[] Indices, List<(int Material, int First, int Count)> Parts )
	{
		public readonly Vector3 Mins = Vertices.Aggregate( new Vector3( float.MaxValue ), ( a, v ) => Vector3.Min( a, v.Position ) );
		public readonly Vector3 Maxs = Vertices.Aggregate( new Vector3( float.MinValue ), ( a, v ) => Vector3.Max( a, v.Position ) );
	}

	/// <summary>A model as GMod draws it at its most detailed: one vertex for each the game's own light files count.</summary>
	sealed class Shape
	{
		public required int Mesh;
		public required (Vector3 P, Vector3 N, bool HalfLambert)[] Vertices;
		/// <summary>The groups of vertices in the order vrad lights them: level of detail, how many, and where they start in
		/// Vertices (-1 for those that aren't drawn).</summary>
		public required List<(int Lod, int Count, int First)> Groups;
		public required bool NormalMapped;
		public required Vector3 Illumination;
	}

	sealed record Lit( Shape Shape, int First, Vector3 Position, Quaternion Rotation, float Scale, Vector3 Origin, byte[]? VertexLight );

	readonly Bsp bsp;
	readonly BspWorld world;
	readonly GmodLighting light;
	readonly MaterialConverter materials;
	readonly Func<string, byte[]?> read;
	readonly string assets, folder;

	readonly List<string> materialLines = [];
	readonly Dictionary<string, int> materialIds = new( StringComparer.Ordinal );
	readonly Dictionary<int, int> blended = [];
	readonly Dictionary<int, (string Name, bool Model)> materialSource = [];
	readonly List<Mesh> meshes = [];
	readonly Dictionary<string, Shape?> shapes = new( StringComparer.Ordinal );
	readonly List<Lit> lit = [];
	readonly List<(byte[] Data, int Size, int Mips)> cubes = [];
	readonly Dictionary<string, int> cubeIds = new( StringComparer.Ordinal );
	readonly List<(Vector3 Position, int Id)> placedCubes = [];
	readonly Dictionary<string, (string Name, bool HasAlpha)?> textures = new( StringComparer.Ordinal );
	readonly HashSet<string> written = new( StringComparer.OrdinalIgnoreCase );
	readonly List<JsonObject> components = [], switches = [];
	int vertexCount;

	const int VertexLightWidth = 4096;
	int atlasWidth = 4096, atlasHeight;
	readonly Dictionary<int, (int X, int Y)> atlas = [];

	/// <summary>The faces that share switchable lights lie together in one rectangle of the lightmap. All those rectangles are in one
	/// block in its corner, because the corner of a texture is all that an s&box script can replace.</summary>
	sealed record SwitchedFaces( int[] Styles, List<int> Faces ) { public int X, Y, W, H; }
	readonly List<SwitchedFaces> switchedFaces = [];
	readonly List<string> switchLines = [];
	(int W, int H) switchedBlock;

	public GmodDraw( Bsp bsp, BspWorld world, GmodLighting light, MaterialConverter materials, Func<string, byte[]?> read, string assets )
	{
		(this.bsp, this.world, this.light, this.materials, this.read, this.assets) = (bsp, world, light, materials, read, assets);
		folder = $"maps/{bsp.Name}/{bsp.Name}_gmod";
		Directory.CreateDirectory( Path.Combine( assets, folder ) );
		LayOutLightmaps();
		var lump = bsp.Lump( 42 );
		for ( var i = 0; i + 16 <= lump.Length; i += 16 )
		{
			int x = BitConverter.ToInt32( lump, i ), y = BitConverter.ToInt32( lump, i + 4 ), z = BitConverter.ToInt32( lump, i + 8 );
			if ( Cube( $"maps/{bsp.Name}/c{x}_{y}_{z}" ) is >= 0 and var id ) placedCubes.Add( (new( x, y, z ), id) );
		}
	}

	// ---- the world

	/// <summary>Faces of the map, drawn from `origin`. Returns the mesh's number, or -1 when nothing of it is drawn.</summary>
	public int Faces( IEnumerable<Poly> polys, Vector3 origin )
	{
		var byMaterial = new Dictionary<int, List<int>>();
		var vertices = new List<Vertex>();
		foreach ( var p in polys )
		{
			if ( p.Points.Count < 3 ) continue;
			var blend = p.Material.EndsWith( MaterialConverter.BlendMark );
			var material = Material( blend ? p.Material[..^MaterialConverter.BlendMark.Length] : p.Material, false );
			if ( blend ) material = Blended( material );
			var normal = p.PlaneIndex >= 0 ? world.Planes[p.PlaneIndex].Normal : Vector3.Zero;
			var facing = Normal( p.Points );
			if ( normal == Vector3.Zero || Vector3.Dot( normal, facing ) < 0 ) normal = facing;
			var first = vertices.Count;
			for ( var i = 0; i < p.Points.Count; i++ )
			{
				var at = p.UvPoints?[i] ?? p.Points[i];
				vertices.Add( new Vertex
				{
					Position = p.Points[i] - origin, Normal = normal, Tangent = Tangent( p, normal ), Uv = TextureUv( p, at ),
					LightmapUv = LightmapUv( p.LightFace, p.LightPoints?[i] ?? at ),
				} );
			}
			if ( !byMaterial.TryGetValue( material, out var indices ) ) byMaterial[material] = indices = [];
			for ( var i = 1; i + 1 < p.Points.Count; i++ ) indices.AddRange( [first, first + i, first + i + 1] );
		}
		return Add( vertices, byMaterial );
	}

	/// <summary>A displacement, drawn from `origin`.</summary>
	public int Displacement( int index, Vector3 origin )
	{
		var d = world.DispInfos[index];
		var face = world.Faces[d.MapFace];
		var corners = world.FaceVertices( d.MapFace );
		if ( corners.Count != 4 ) return -1;
		var template = BrushGeometry.MakePoly( world, face.TexInfo, [] );
		var start = Enumerable.Range( 0, 4 ).MinBy( i => Vector3.DistanceSquared( corners[i], d.Start ) );
		var c = Enumerable.Range( 0, 4 ).Select( i => corners[(start + i) % 4] ).ToArray();
		var n = (1 << d.Power) + 1;
		var flat = new Vector3[n * n]; var pos = new Vector3[n * n];
		for ( var i = 0; i < n; i++ )
			for ( var j = 0; j < n; j++ )
			{
				float u = j / (float)(n - 1), v = i / (float)(n - 1);
				flat[i * n + j] = Vector3.Lerp( Vector3.Lerp( c[0], c[1], v ), Vector3.Lerp( c[3], c[2], v ), u );
				var dv = world.DispVerts[d.VertStart + i * n + j];
				pos[i * n + j] = flat[i * n + j] + dv.Vec * dv.Dist;
			}
		var front = world.Planes[face.Plane].Normal;
		var vertices = new List<Vertex>();
		for ( var i = 0; i < n; i++ )
			for ( var j = 0; j < n; j++ )
			{
				var across = pos[i * n + Math.Min( j + 1, n - 1 )] - pos[i * n + Math.Max( j - 1, 0 )];
				var down = pos[Math.Min( i + 1, n - 1 ) * n + j] - pos[Math.Max( i - 1, 0 ) * n + j];
				var normal = Vector3.Cross( across, down );
				normal = normal.LengthSquared() > 1e-12f ? Vector3.Normalize( normal ) : front;
				if ( Vector3.Dot( normal, front ) < 0 ) normal = -normal;
				var luxels = light.Has( d.MapFace ) ? light.LuxelCount( d.MapFace ) : (1, 1);
				vertices.Add( new Vertex
				{
					Position = pos[i * n + j] - origin, Normal = normal, Tangent = Tangent( template, normal ), Uv = TextureUv( template, flat[i * n + j] ),
					LightmapUv = AtlasUv( d.MapFace, new( j / (float)(n - 1) * (luxels.Item1 - 1), i / (float)(n - 1) * (luxels.Item2 - 1) ) ),
					A = (byte)Math.Clamp( MathF.Round( world.DispVerts[d.VertStart + i * n + j].Alpha ), 0, 255 ),
				} );
			}
		var indices = new List<int>();
		for ( var i = 0; i < n - 1; i++ )
			for ( var j = 0; j < n - 1; j++ )
			{
				int[] q = [i * n + j, (i + 1) * n + j, (i + 1) * n + j + 1, i * n + j + 1];
				// Source splits displacement quads along alternating diagonals
				if ( ((i + j) & 1) == 1 ) q = [q[1], q[2], q[3], q[0]];
				if ( Vector3.Dot( Vector3.Cross( flat[q[1]] - flat[q[0]], flat[q[2]] - flat[q[0]] ), front ) < 0 ) Array.Reverse( q );
				indices.AddRange( [q[0], q[1], q[2], q[0], q[2], q[3]] );
			}
		return Add( vertices, new() { [Material( template.Material, false )] = indices } );
	}

	/// <summary>A copy of a mesh in see-through materials, for what fades.</summary>
	public int BlendedCopy( int mesh )
	{
		var m = meshes[mesh];
		meshes.Add( new Mesh( m.Vertices, m.Indices, m.Parts.Select( p => (Blended( p.Material ), p.First, p.Count) ).ToList() ) );
		return meshes.Count - 1;
	}

	int Add( List<Vertex> vertices, Dictionary<int, List<int>> byMaterial )
	{
		var indices = new List<int>(); var parts = new List<(int, int, int)>();
		foreach ( var (material, list) in byMaterial.Where( m => m.Value.Count > 0 ) )
		{
			parts.Add( (material, indices.Count, list.Count) );
			indices.AddRange( list );
		}
		if ( parts.Count == 0 ) return -1;
		meshes.Add( new Mesh( vertices.ToArray(), indices.ToArray(), parts ) );
		return meshes.Count - 1;
	}

	static Vector3 Normal( List<Vector3> points )
	{
		var sum = Vector3.Zero;
		for ( var i = 1; i + 1 < points.Count; i++ ) sum += Vector3.Cross( points[i] - points[0], points[i + 1] - points[0] );
		return sum.LengthSquared() > 1e-12f ? Vector3.Normalize( sum ) : Vector3.UnitZ;
	}

	static Vector4 TextureUv( Poly p, Vector3 at ) => new(
		(Vector3.Dot( p.UAxis, at ) / p.Scale.X + p.Offset.X) / Math.Max( 1, p.TexWidth ),
		(Vector3.Dot( p.VAxis, at ) / p.Scale.Y + p.Offset.Y) / Math.Max( 1, p.TexHeight ), 0, 0 );

	/// <summary>The engine's tangents for a surface, from the directions its texture runs in.</summary>
	static Vector4 Tangent( Poly p, Vector3 normal )
	{
		Vector3 s = p.UAxis * MathF.Sign( p.Scale.X ), t = p.VAxis * MathF.Sign( p.Scale.Y );
		var across = Vector3.Cross( normal, s );
		if ( across.LengthSquared() < 1e-12f ) return new( 1, 0, 0, 1 );
		across = Vector3.Normalize( across );
		var along = Vector3.Normalize( Vector3.Cross( across, normal ) );
		return new( along, Vector3.Dot( normal, Vector3.Cross( s, t ) ) < 0 ? -1 : 1 );
	}

	// ---- lightmaps

	void LayOutLightmaps()
	{
		var faces = Enumerable.Range( 0, world.Faces.Length ).Where( light.Has ).ToList();
		// a rectangle for every set of switchable lights, laid out inside first, then placed as if it were one face
		var inside = new Dictionary<int, (int X, int Y)>();
		foreach ( var set in faces.Where( f => light.SwitchableStyles( f ).Length > 0 ).GroupBy( f => string.Join( ',', light.SwitchableStyles( f ) ) ).OrderBy( g => g.Key, StringComparer.Ordinal ) )
		{
			var group = new SwitchedFaces( light.SwitchableStyles( set.First() ), set.ToList() );
			var sizes = group.Faces.Select( f => (f, light.LuxelCount( f )) ).ToList();
			var wide = Math.Max( sizes.Max( i => i.Item2.W ), (int)MathF.Ceiling( MathF.Sqrt( sizes.Sum( i => i.Item2.W * i.Item2.H ) ) ) );
			(group.W, group.H) = Shelves( sizes, wide, inside );
			switchedFaces.Add( group );
		}
		var groups = switchedFaces.Select( ( g, i ) => (i, (g.W, g.H)) ).ToList();
		var corners = new Dictionary<int, (int X, int Y)>();
		if ( groups.Count > 0 ) switchedBlock = Shelves( groups, Math.Max( groups.Max( g => g.Item2.W ), (int)MathF.Ceiling( MathF.Sqrt( groups.Sum( g => g.Item2.W * g.Item2.H ) ) ) ), corners );
		foreach ( var (i, at) in corners )
		{
			(switchedFaces[i].X, switchedFaces[i].Y) = at;
			foreach ( var f in switchedFaces[i].Faces ) inside[f] = (at.X + inside[f].X, at.Y + inside[f].Y);
		}
		var items = faces.Where( f => !inside.ContainsKey( f ) ).Select( f => (f, light.LuxelCount( f )) ).ToList();
		for ( ; ; atlasWidth *= 2 )
		{
			atlas.Clear();
			atlasHeight = Math.Max( 1, Shelves( items, atlasWidth, atlas, switchedBlock ).H );
			if ( atlasHeight <= atlasWidth || atlasWidth >= 16384 ) break;
		}
		foreach ( var (f, at) in inside ) atlas[f] = at;
	}

	/// <summary>Puts rectangles in rows, the tallest first, around what is in the corner already. Returns the size of what they fill.</summary>
	static (int W, int H) Shelves( List<(int Id, (int W, int H) Size)> items, int width, Dictionary<int, (int X, int Y)> places, (int W, int H) corner = default )
	{
		int x = corner.W, y = 0, row = 0, right = corner.W;
		foreach ( var (id, size) in items.OrderByDescending( i => i.Size.H ).ThenBy( i => i.Id ) )
		{
			var left = y < corner.H ? corner.W : 0;
			if ( x > left && x + size.W > width ) { y += row; row = 0; x = y < corner.H ? corner.W : 0; }
			places[id] = (x, y);
			x += size.W; row = Math.Max( row, size.H ); right = Math.Max( right, x );
		}
		return (right, Math.Max( corner.H, y + row ));
	}

	Vector4 LightmapUv( int face, Vector3 at ) => face >= 0 && light.Has( face ) ? AtlasUv( face, light.LuxelPosition( face, at ) ) : Vector4.Zero;

	Vector4 AtlasUv( int face, Vector2 luxel ) => atlas.TryGetValue( face, out var at )
		? new( (at.X + luxel.X + 0.5f) / atlasWidth, (at.Y + luxel.Y + 0.5f) / atlasHeight, 0, 0 ) : Vector4.Zero;

	byte[] LightmapPixels()
	{
		var pixels = new byte[atlasWidth * atlasHeight * 4];
		Parallel.ForEach( atlas, entry => FacePixels( entry.Key, light.OnStyles, pixels, atlasWidth, entry.Value.X, entry.Value.Y ) );
		return pixels;
	}

	/// <summary>Writes a face's light, with these styles on, into a picture.</summary>
	void FacePixels( int face, IReadOnlySet<int> on, byte[] pixels, int width, int left, int top )
	{
		// the engine keeps an LDR lightmap in 8 bits as pow( light, 1 / 2.2 ) / 2, and its shader reads that as sRGB. HDR light is
		// linear and has no such detour, so it is stored to come out as it is
		byte Store( float v )
		{
			if ( !light.Hdr ) return (byte)Math.Clamp( (int)(MathF.Pow( MathF.Max( v, 0 ), 1 / 2.2f ) * 127.5f + 0.5f), 0, 255 );
			v = MathF.Max( v, 0 ) / 4.5947934f;
			return (byte)Math.Clamp( (int)((v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow( v, 1 / 2.4f ) - 0.055f) * 255 + 0.5f), 0, 255 );
		}
		var (w, h) = light.LuxelCount( face );
		for ( var y = 0; y < h; y++ )
			for ( var x = 0; x < w; x++ )
			{
				var v = light.LuxelAt( face, x, y, on );
				var o = ((top + y) * width + left + x) * 4;
				pixels[o] = Store( v.X ); pixels[o + 1] = Store( v.Y ); pixels[o + 2] = Store( v.Z ); pixels[o + 3] = 255;
			}
	}

	// ---- switchable lights

	/// <summary>What is on in one state of a few switchable lights (a bit each); every other light that starts on stays on.</summary>
	HashSet<int> StateOf( int[] styles, int state ) => light.OnStyles.Where( s => Array.IndexOf( styles, s ) is var i && (i < 0 || (state >> i & 1) != 0) ).ToHashSet();

	/// <summary>Notes a rectangle of the lightmap ("l") or of the vertex light ("v") that these lights change, with a file for
	/// every combination of them, made exactly as the engine adds them up.</summary>
	void Switched( string kind, int x, int y, int w, int h, int[] styles, Func<IReadOnlySet<int>, byte[]> pixels )
	{
		for ( var state = 0; state < 1 << styles.Length; state++ ) Write( $"switch_{switchLines.Count}_{state}", Bgr( pixels( StateOf( styles, state ) ), w, w, h ) );
		switchLines.Add( $"{kind} {x} {y} {w} {h} {string.Join( ',', styles )}" );
	}

	/// <summary>The corner of a picture as a .tga file: the one kind of picture an s&box script can make out of bytes and get back
	/// exactly. The files above hold the same pixels, to be copied into it.</summary>
	void Corner( string name, byte[] pixels, int width, int w, int h )
	{
		if ( w * h == 0 ) return;
		byte[] header = [0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)w, (byte)(w >> 8), (byte)h, (byte)(h >> 8), 24, 0x20];
		Write( name, [.. header, .. Bgr( pixels, width, w, h )] );
	}

	static byte[] Bgr( byte[] pixels, int width, int w, int h )
	{
		var bgr = new byte[w * h * 3];
		for ( var y = 0; y < h; y++ )
			for ( var x = 0; x < w; x++ )
			{
				int from = (y * width + x) * 4, to = (y * w + x) * 3;
				(bgr[to], bgr[to + 1], bgr[to + 2]) = (pixels[from + 2], pixels[from + 1], pixels[from]);
			}
		return bgr;
	}

	void SwitchedLightmaps()
	{
		foreach ( var g in switchedFaces )
		{
			var styles = g.Styles.Where( light.OnStyles.Contains ).ToArray();
			if ( styles.Length == 0 ) continue;
			Switched( "l", g.X, g.Y, g.W, g.H, styles, on =>
			{
				var pixels = new byte[g.W * g.H * 4];
				foreach ( var f in g.Faces ) FacePixels( f, on, pixels, g.W, atlas[f].X - g.X, atlas[f].Y - g.Y );
				return pixels;
			} );
		}
	}

	// ---- materials

	/// <summary>The number of a GMod material, as the world or as a model draws it.</summary>
	int Material( string name, bool model )
	{
		name = Paths.Norm( name );
		var key = (model ? "m|" : "w|") + name;
		if ( materialIds.TryGetValue( key, out var id ) ) return id;
		materialSource[materialLines.Count] = (name, model);
		materialLines.Add( Line( name, model, false ) );
		return materialIds[key] = materialLines.Count - 1;
	}

	/// <summary>The see-through twin of a material; itself when it is see-through already.</summary>
	int Blended( int material )
	{
		if ( blended.TryGetValue( material, out var id ) ) return id;
		if ( Regex.IsMatch( materialLines[material], " F_(TRANSLUCENT|ALPHA_TEST)=1" ) ) return blended[material] = material;
		var (name, model) = materialSource[material];
		materialSource[materialLines.Count] = (name, model);
		materialLines.Add( Line( name, model, true ) );
		return blended[material] = materialLines.Count - 1;
	}

	/// <summary>Whether a surface of the map is a real mirror.</summary>
	public bool HasMirrors { get; private set; }

	string Line( string name, bool model, bool blend )
	{
		if ( name == "tools/toolsblack" ) return "gmod Tint=0,0,0" + (blend ? " F_TRANSLUCENT=1" : "");
		// what isn't drawn this way keeps the s&box material made for it
		if ( materials.Source( name ) is not { } vmt || vmt.Shader is "water" or "refract" || vmt.Shader.StartsWith( "water" ) || materials.Get( name ) is var vmat && vmat.StartsWith( "materials/tools/" ) )
		{
			var path = materials.Get( name );
			return "vmat " + (blend ? materials.Blended( path ) : path);
		}
		var kv = vmt.Kv;
		var shader = vmt.Shader.ToLowerInvariant();
		string? Text( string k ) => kv.TryGetValue( k, out var v ) && v.Trim().Length > 0 ? v.Trim() : null;
		bool Flag( string k ) => Text( k ) is "1" or "true";
		float Number( string k, float none ) => Text( k ) is { } s && Regex.Match( s, @"-?\d*\.?\d+" ) is { Success: true } m ? float.Parse( m.Value, CultureInfo.InvariantCulture ) : none;
		Vector3 Colour( string k )
		{
			if ( Text( k ) is not { } s ) return Vector3.One;
			var v = Regex.Matches( s, @"-?\d*\.?\d+" ).Select( m => float.Parse( m.Value, CultureInfo.InvariantCulture ) * (s.Contains( '{' ) ? 1 / 255f : 1) ).ToArray();
			return v.Length >= 3 ? new( v[0], v[1], v[2] ) : v.Length > 0 ? new( v[0] ) : Vector3.One;
		}
		// Source's GammaToLinear leaves what is brighter than white alone
		static Vector3 Linear( Vector3 c )
		{
			static float One( float v ) => v > 1 ? v : MathF.Pow( MathF.Max( v, 0 ), 2.2f );
			return new( One( c.X ), One( c.Y ), One( c.Z ) );
		}
		var sb = new StringBuilder( "gmod" );
		void Set( string field, string value ) => sb.Append( ' ' ).Append( field ).Append( '=' ).Append( value );
		void SetNumber( string field, float value ) => Set( field, N( value ) );
		void SetColour( string field, Vector3 v ) => Set( field, $"{N( v.X )},{N( v.Y )},{N( v.Z )}" );

		var unlit = shader is "unlitgeneric" or "unlittwotexture" or "sprite" or "spritecard" or "monitorscreen";
		// the engine takes a model's colours from gamma to linear, the world's as they are
		var likeModel = model || unlit;
		var tint = Colour( "$color" ) * Colour( "$color2" );
		SetColour( "Tint", likeModel ? Linear( tint ) : tint );
		var baseTexture = Text( "$basetexture" ) is { } bt ? TextureFile( bt ) : null;
		if ( baseTexture is { } b ) Set( "Base", b.Name );
		SetNumber( "LightSource", unlit ? 0 : model ? 2 : 1 );
		if ( Text( "$basetexture2" ) is { } second && (shader is "worldvertextransition" or "lightmapped_4wayblend" or "lightmappedgeneric") && TextureFile( second ) is { } b2 )
		{
			Set( "Base2", b2.Name );
			Set( "TwoTextures", "1" );
		}
		if ( Text( "$detail" ) is { } detail && (int)Number( "$detailblendmode", 0 ) is var mode && mode is 0 or 5 && TextureFile( detail ) is { } dt )
		{
			Set( "Detail", dt.Name );
			SetNumber( "DetailScale", Number( "$detailscale", 4 ) );
			// 0 darkens and brightens the surface, 5 glows on top of it
			SetNumber( mode == 0 ? "DetailBlend" : "DetailGlow", Number( "$detailblendfactor", 1 ) );
		}
		var selfIllum = Flag( "$selfillum" );
		if ( selfIllum )
		{
			Set( "SelfIllum", "1" );
			SetColour( "SelfIllumTint", Colour( "$selfillumtint" ) );
			if ( Text( "$selfillummask" ) is { } mask && TextureFile( mask ) is { } mt ) { Set( "SelfIllumMask", mt.Name ); Set( "SelfIllumMasked", "1" ); }
		}

		var bump = (Text( "$bumpmap" ) ?? Text( "$normalmap" )) is { } bm ? TextureFile( bm ) : null;
		// a real mirror (func_reflective_glass): the engine draws the scene again from the other side, and MpPrtMirrors does too.
		// Its shader has no cubemap. What it shows of the scene behind it ($refracttexture) is left out
		if ( shader == "lightmappedreflective" && Text( "$reflecttexture" ) is not null )
		{
			HasMirrors = true;
			Set( "Mirror", "1" );
			SetNumber( "MirrorAmount", Number( "$reflectamount", 0.8f ) );
			SetColour( "MirrorTint", Linear( Colour( "$reflecttint" ) ) );
			var least = Number( "$minreflectivity", 0 );
			// without a view of what is behind it the mirror is as strong from every side
			SetColour( "MirrorFresnel", Text( "$refracttexture" ) is null ? new( 0, 1, 1 ) : new( Number( "$maxreflectivity", 1 ) - least, Number( "$fresnelpower", 5 ), least ) );
			if ( (Text( "$normalmap" ) is { } nm ? TextureFile( nm ) : bump) is { } mb ) Set( "MirrorBump", mb.Name );
			if ( Text( "$envmapmask" ) is { } mm && TextureFile( mm ) is { } mirrorMask ) Set( "MirrorMask", mirrorMask.Name );
		}
		else if ( shader != "lightmappedreflective" && Text( "$envmap" ) is { } env )
		{
			// vbsp gives a world material the name of its cubemap; a model takes the one nearest to it
			var nearest = env.Equals( "env_cubemap", StringComparison.OrdinalIgnoreCase );
			var cube = nearest ? -1 : Cube( env );
			if ( nearest || cube >= 0 )
			{
				if ( cube >= 0 ) { Set( "Env", cube.ToString( CultureInfo.InvariantCulture ) ); Set( "OwnEnv", "1" ); }
				var envTint = Colour( "$envmaptint" );
				SetColour( "EnvTint", likeModel ? Linear( envTint ) : envTint );
				if ( bump is { } n )
				{
					Set( "Bump", n.Name );
					if ( !Flag( "$ssbump" ) ) Set( "UseBump", "1" );
					if ( Flag( "$normalmapalphaenvmapmask" ) ) Set( "NormalAlphaMask", "1" );
				}
				if ( Text( "$envmapmask" ) is { } em && TextureFile( em ) is { } mask ) Set( "EnvMask", mask.Name );
				if ( Flag( "$basealphaenvmapmask" ) ) Set( "BaseAlphaMask", "1" );
				float contrast = Number( "$envmapcontrast", 0 ), saturation = Number( "$envmapsaturation", 1 );
				// the world's shader has a fast path that only knows a contrast of 0 or 1, and no saturation. The engine takes it
				// unless the material has a fresnel reflection, a glow colour, or both a contrast in between and a saturation
				if ( !likeModel && Number( "$fresnelreflection", 1 ) == 1 && (!selfIllum || Colour( "$selfillumtint" ) == Vector3.One) && (contrast is 0 or 1 || saturation == 1) )
				{
					contrast = contrast == 1 ? 1 : 0;
					saturation = 1;
				}
				SetNumber( "EnvContrast", contrast );
				SetNumber( "EnvSaturation", saturation );
				if ( !likeModel || Text( "$fresnelreflection" ) is not null ) SetNumber( "Fresnel", Number( "$fresnelreflection", 1 ) );
			}
		}

		// the alpha of the texture is only opacity when it isn't a mask for something else
		var alphaIsMask = selfIllum && Text( "$selfillummask" ) is null || Flag( "$basealphaenvmapmask" );
		var alpha = Number( "$alpha", 1 );
		if ( Flag( "$alphatest" ) && !alphaIsMask )
		{
			Set( "UseAlpha", "1" );
			SetNumber( "AlphaCutoff", Number( "$alphatestreference", 0.5f ) );
			Set( "F_ALPHA_TEST", "1" );
		}
		else if ( Flag( "$additive" ) )
		{
			if ( baseTexture?.HasAlpha == true && !alphaIsMask ) Set( "UseAlpha", "1" );
			Set( "AdditiveSurface", "1" );
			Set( "F_TRANSLUCENT", "1" );
			Set( "F_ADDITIVE_BLEND", "1" );
		}
		else if ( Flag( "$translucent" ) && !alphaIsMask )
		{
			Set( "UseAlpha", "1" );
			Set( "F_TRANSLUCENT", "1" );
		}
		else if ( blend || alpha < 1 ) Set( "F_TRANSLUCENT", "1" );
		if ( alpha < 1 ) SetNumber( "Alpha", alpha );
		if ( Flag( "$nocull" ) ) Set( "F_RENDER_BACKFACES", "1" );
		if ( Flag( "$nofog" ) ) Set( "Fogged", "0" );
		return sb.ToString();
	}

	static string N( float v ) => v.ToString( "0.######", CultureInfo.InvariantCulture );

	static string TexturePath( string name ) => "materials/" + Regex.Replace( Regex.Replace( Paths.Norm( name ), "^materials/", "" ), @"\.vtf$", "" );

	/// <summary>Copies a texture out of the game's files, once. Its name says what is in it: number_format_width_height_mips.</summary>
	(string Name, bool HasAlpha)? TextureFile( string name )
	{
		var path = TexturePath( name ) + ".vtf";
		if ( textures.TryGetValue( path, out var known ) ) return known;
		if ( read( path ) is not { } vtf ) { materials.Problems.Add( $"texture not found: {path}" ); return textures[path] = null; }
		try
		{
			var t = Vtf.Raw( vtf );
			var file = $"t{textures.Count}_{t.Format}_{t.W}_{t.H}_{t.Mips}";
			Write( file, t.Data );
			return textures[path] = (file, t.HasAlpha);
		}
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or ArgumentException or IndexOutOfRangeException )
		{
			materials.Problems.Add( $"texture unreadable: {path} ({e.Message})" );
			return textures[path] = null;
		}
	}

	int Cube( string name )
	{
		var path = TexturePath( name );
		if ( cubeIds.TryGetValue( path, out var id ) ) return id;
		var vtf = read( path + ".vtf" ) ?? read( path + ".hdr.vtf" );
		if ( vtf is null || Vtf.Sizes( vtf ) is not { } size || size.W != size.H ) return cubeIds[path] = -1;
		try
		{
			var data = new MemoryStream();
			for ( var mip = size.Mips - 1; mip >= 0; mip-- )
				for ( var face = 0; face < 6; face++ )
				{
					var image = Vtf.Decode( vtf, face, mip );
					if ( !image.IsEnvmap ) return cubeIds[path] = -1;
					data.Write( image.Rgba );
				}
			cubes.Add( (data.ToArray(), size.W, size.Mips) );
			return cubeIds[path] = cubes.Count - 1;
		}
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or ArgumentException or IndexOutOfRangeException ) { return cubeIds[path] = -1; }
	}

	int NearestCube( Vector3 at ) => placedCubes.Count == 0 ? -1 : placedCubes.MinBy( c => Vector3.DistanceSquared( c.Position, at ) ).Id;

	// ---- models

	/// <summary>A model where it stands, with its light. bone: only the part of it that moves with that bone, placed by where the
	/// bone is. lightAt: where the game takes its light, when the mapper chose that. vertexLight: the light vrad stored for a
	/// static prop. Null when the model can't be read.</summary>
	public JsonObject[]? Model( string mdl, int skin, Vector3 position, Quaternion rotation, float scale, Vector3? lightAt, byte[]? vertexLight = null, string tint = "1,1,1,1", int bone = -1,
		(Vector3 Position, Quaternion Rotation)? whole = null )
	{
		if ( ShapeOf( mdl, skin, bone ) is not { } shape ) return null;
		var (at, turned) = whole ?? (position, rotation);
		var origin = lightAt ?? at + Vector3.Transform( shape.Illumination * scale, turned );
		var first = vertexCount;
		vertexCount += shape.Vertices.Length;
		lit.Add( new Lit( shape, first, position, rotation, scale, origin, shape.NormalMapped ? null : vertexLight ) );
		return Drawn( shape.Mesh, tint, first, NearestCube( origin ) );
	}

	/// <summary>The components that draw a mesh of the world at `position`.</summary>
	public JsonObject[] World( int mesh, Vector3 position, string renderType = "On" ) => Drawn( mesh, "1,1,1,1", 0, NearestCube( position + (meshes[mesh].Mins + meshes[mesh].Maxs) / 2 ), renderType );

	JsonObject[] Drawn( int mesh, string tint, int first, int cube, string renderType = "On" )
	{
		var data = Baker.Component( "MpPrtGmod", ("Folder", folder), ("Stamp", ""), ("Mesh", mesh), ("Light", first), ("Cube", cube) );
		components.Add( data );
		return [data, Baker.Component( "Sandbox.ModelRenderer", ("Model", null), ("RenderType", renderType), ("Tint", tint) )];
	}

	/// <summary>Registers the switch of a light whose light is in these files.</summary>
	public void Switch( JsonObject component, int style )
	{
		(component["Style"], component["Folder"]) = (style, folder);
		switches.Add( component );
	}

	/// <summary>Registers a component that was copied from one this made.</summary>
	public void Copied( JsonObject component, int mesh )
	{
		component["Mesh"] = mesh;
		components.Add( component );
	}

	Shape? ShapeOf( string mdlPath, int skin, int onlyBone )
	{
		mdlPath = Paths.Norm( mdlPath );
		var key = $"{mdlPath}|{skin}|{onlyBone}";
		if ( shapes.TryGetValue( key, out var shape ) ) return shape;
		try { shape = ReadShape( mdlPath, skin, onlyBone ); }
		catch ( Exception e ) when ( e is ArgumentException or IndexOutOfRangeException or InvalidDataException or OverflowException ) { shape = null; }
		return shapes[key] = shape;
	}

	Shape? ReadShape( string mdlPath, int skin, int onlyBone )
	{
		var path = mdlPath.EndsWith( ".mdl" ) ? mdlPath[..^4] : mdlPath;
		if ( read( path + ".mdl" ) is not { } mdl || read( path + ".vvd" ) is not { } vvd
			|| (read( path + ".dx90.vtx" ) ?? read( path + ".vtx" ) ?? read( path + ".dx80.vtx" ) ?? read( path + ".sw.vtx" )) is not { } vtx ) return null;
		int Int( byte[] d, int at ) => BitConverter.ToInt32( d, at );
		string Name( int at ) => Encoding.UTF8.GetString( mdl, at, Array.IndexOf( mdl, (byte)0, at ) - at );

		var source = ModelConverter.ReadVvd( vvd );
		var tangents = ModelConverter.ReadTangents( vvd );
		var bones = source.Select( v => v.Bone ).ToArray();
		// where each bone has its vertices: around the bone itself for a part of its own, in the model's idle pose otherwise
		var pose = onlyBone >= 0 ? BonePose.PoseToBone( mdl ) : BonePose.Build( mdl );
		if ( onlyBone >= 0 && (pose is null || onlyBone >= pose.Length) ) return null;
		for ( var i = 0; i < source.Length; i++ )
		{
			var (p, n, uv, bone) = source[i];
			var by = onlyBone >= 0 ? onlyBone : bone;
			if ( pose is null || by >= pose.Length ) continue;
			source[i] = (pose[by].Point( p ), Vector3.Normalize( pose[by].Dir( n ) ), uv, bone);
			var t = pose[by].Dir( new( tangents[i].X, tangents[i].Y, tangents[i].Z ) );
			tangents[i] = new( t.LengthSquared() > 1e-12f ? Vector3.Normalize( t ) : Vector3.UnitX, tangents[i].W );
		}

		int textureCount = Int( mdl, 204 ), textureAt = Int( mdl, 208 ), folderCount = Int( mdl, 212 ), folderAt = Int( mdl, 216 );
		int skinWidth = Int( mdl, 220 ), skins = Int( mdl, 224 ), skinAt = Int( mdl, 228 );
		if ( skin < 0 || skin >= skins ) skin = 0;
		var folders = Enumerable.Range( 0, folderCount ).Select( i => Paths.Norm( Name( Int( mdl, folderAt + i * 4 ) ) ) ).ToList();
		var names = Enumerable.Range( 0, textureCount ).Select( i => Paths.Norm( Name( textureAt + i * 64 + Int( mdl, textureAt + i * 64 ) ) ) ).ToList();
		string MaterialName( int index )
		{
			var texture = skinWidth > 0 && index < skinWidth ? BitConverter.ToInt16( mdl, skinAt + (skin * skinWidth + index) * 2 ) : index;
			var candidates = (folders.Count > 0 ? folders : [""]).Select( f => Paths.Norm( f + "/" + names[texture] ) ).ToList();
			return candidates.FirstOrDefault( c => read( "materials/" + c + ".vmt" ) is not null ) ?? candidates[0];
		}
		bool Has( string material, string key ) => materials.Source( material ) is { } m && m.Kv.TryGetValue( key, out var v ) && v.Trim().Length > 0;
		var all = Enumerable.Range( 0, Math.Max( 1, skinWidth > 0 ? skinWidth : textureCount ) ).Where( i => i < Math.Max( skinWidth, textureCount ) ).Select( MaterialName ).ToList();

		var vertices = new List<Vertex>(); var plain = new List<(Vector3, Vector3, bool)>();
		var groups = new List<(int, int, int)>();
		var byMaterial = new Dictionary<int, List<int>>();
		var version = Int( mdl, 4 );
		for ( var part = 0; part < Math.Min( Int( mdl, 232 ), Int( vtx, 28 ) ); part++ )
		{
			int partAt = Int( mdl, 236 ) + part * 16, modelsAt = partAt + Int( mdl, partAt + 12 ), vtxPart = Int( vtx, 32 ) + part * 8;
			for ( var m = 0; m < Math.Min( Int( mdl, partAt + 4 ), Int( vtx, vtxPart ) ); m++ )
			{
				int modelAt = modelsAt + m * 148, meshesAt = modelAt + Int( mdl, modelAt + 76 ), firstVertex = Int( mdl, modelAt + 84 ) / 48;
				int vtxModel = vtxPart + Int( vtx, vtxPart + 4 ) + m * 8, lods = vtxModel + Int( vtx, vtxModel + 4 );
				for ( var lod = 0; lod < Int( vtx, vtxModel ); lod++ )
				{
					int lodAt = lods + lod * 12, vtxMeshes = lodAt + Int( vtx, lodAt + 4 );
					for ( var k = 0; k < Int( mdl, modelAt + 72 ); k++ )
					{
						int meshAt = meshesAt + k * 116, vtxMesh = vtxMeshes + k * 9, stripCount = Int( vtx, vtxMesh ), stripsAt = vtxMesh + Int( vtx, vtxMesh + 4 );
						var stripSize = ModelConverter.StripGroupSize( vtx, stripsAt, stripCount, version );
						for ( var g = 0; g < stripCount; g++ )
						{
							int strip = stripsAt + g * stripSize, count = Int( vtx, strip ), verticesAt = strip + Int( vtx, strip + 4 ), indexCount = Int( vtx, strip + 8 ), indicesAt = strip + Int( vtx, strip + 12 );
							// only the first model of a body part, at its most detailed, is drawn
							if ( lod != 0 || m != 0 ) { groups.Add( (lod, count, -1) ); continue; }
							var first = vertices.Count;
							groups.Add( (lod, count, first) );
							var materialName = MaterialName( Int( mdl, meshAt ) );
							var material = Material( materialName, true );
							var half = materials.Source( materialName )?.Kv.GetValueOrDefault( "$halflambert" )?.Trim() == "1";
							var from = new int[count];
							for ( var v = 0; v < count; v++ )
							{
								from[v] = Math.Clamp( firstVertex + Int( mdl, meshAt + 12 ) + BitConverter.ToUInt16( vtx, verticesAt + v * 9 + 4 ), 0, source.Length - 1 );
								var (p, n, uv, _) = source[from[v]];
								var number = vertices.Count;
								vertices.Add( new Vertex { Position = p, Normal = n, Uv = new( uv.X, uv.Y, 0, 0 ), Tangent = tangents[from[v]], R = (byte)number, G = (byte)(number >> 8), B = (byte)(number >> 16) } );
								plain.Add( (p, n, half) );
							}
							if ( !byMaterial.TryGetValue( material, out var indices ) ) byMaterial[material] = indices = [];
							for ( var i = 0; i + 2 < indexCount; i += 3 )
							{
								int a = BitConverter.ToUInt16( vtx, indicesAt + i * 2 ), b = BitConverter.ToUInt16( vtx, indicesAt + i * 2 + 2 ), c = BitConverter.ToUInt16( vtx, indicesAt + i * 2 + 4 );
								if ( a >= count || b >= count || c >= count || onlyBone >= 0 && bones[from[a]] != onlyBone ) continue;
								// Source winds its triangles clockwise, s&box counter-clockwise
								indices.AddRange( [first + a, first + c, first + b] );
							}
						}
					}
				}
			}
		}
		var mesh = Add( vertices, byMaterial );
		if ( mesh < 0 ) return null;
		float F( int at ) => BitConverter.ToSingle( mdl, at );
		return new Shape
		{
			Mesh = mesh, Vertices = plain.ToArray(), Groups = groups, NormalMapped = all.Any( m => Has( m, "$bumpmap" ) || Has( m, "$normalmap" ) ), Illumination = new( F( 92 ), F( 96 ), F( 100 ) ),
		};
	}

	// ---- the light of models

	// more lights than this on one prop, and the faintest stay on: every combination of them is a file
	const int MostSwitched = 5;

	byte[] VertexLightPixels( LeafAmbient? ambient, ModelLighting? lights, out int height, out int fromMap )
	{
		// props that share switchable lights get rows of their own, at the top, so that a switch only has to replace those
		var switches = new int[lit.Count][];
		Parallel.For( 0, lit.Count, i => switches[i] = (lights?.LightsAt( lit[i].Origin ) ?? []).Where( l => l.L.Style >= GmodLighting.FirstSwitchable ).GroupBy( l => l.L.Style )
			.OrderByDescending( g => g.Sum( l => l.Color.X + l.Color.Y + l.Color.Z ) ).Take( MostSwitched ).Select( g => g.Key ).Order().ToArray() );
		var moved = new Dictionary<int, int>();
		var groups = new List<(int[] Styles, List<Lit> Items, int Row, int Rows)>();
		var next = 0;
		foreach ( var set in Enumerable.Range( 0, lit.Count ).GroupBy( i => string.Join( ',', switches[i] ) ).OrderBy( g => g.Key == "" ).ThenBy( g => g.Key, StringComparer.Ordinal ) )
		{
			var items = new List<Lit>();
			var first = next;
			foreach ( var i in set )
			{
				moved[lit[i].First] = next;
				items.Add( lit[i] with { First = next } );
				next += lit[i].Shape.Vertices.Length;
			}
			var styles = switches[set.First()];
			next = (next + VertexLightWidth - 1) / VertexLightWidth * VertexLightWidth;
			groups.Add( (styles, items, first / VertexLightWidth, (next - first) / VertexLightWidth) );
		}
		foreach ( var c in components ) if ( moved.TryGetValue( c["Light"]!.GetValue<int>(), out var to ) ) c["Light"] = to;
		height = Math.Max( 1, next / VertexLightWidth );
		var pixels = new byte[VertexLightWidth * height * 4];
		var stored = 0;
		foreach ( var g in groups )
		{
			Parallel.ForEach( g.Items, item => { if ( PropPixels( item, ambient, lights, light.OnStyles, pixels, 0 ) ) Interlocked.Increment( ref stored ); } );
			if ( g.Styles.Length == 0 ) continue;
			Switched( "v", 0, g.Row, VertexLightWidth, g.Rows, g.Styles, on =>
			{
				var part = new byte[VertexLightWidth * g.Rows * 4];
				Parallel.ForEach( g.Items, item => PropPixels( item, ambient, lights, on, part, g.Row * VertexLightWidth ) );
				return part;
			} );
		}
		Corner( "switch_v", pixels, VertexLightWidth, VertexLightWidth, groups.Where( g => g.Styles.Length > 0 ).Sum( g => g.Rows ) );
		fromMap = stored;
		return pixels;
	}

	/// <summary>Writes the light of one prop's vertices with these light styles on, into a picture that starts at vertex `start`.
	/// Returns whether it is the light the map stores for the prop.</summary>
	bool PropPixels( Lit item, LeafAmbient? ambient, ModelLighting? lights, IReadOnlySet<int> on, byte[] pixels, int start )
	{
		void Store( int vertex, Vector3 v )
		{
			byte One( float c ) => (byte)Math.Clamp( (int)(MathF.Pow( MathF.Max( c, 0 ), 1 / 2.2f ) * 127.5f + 0.5f), 0, 255 );
			var o = (item.First - start + vertex) * 4;
			pixels[o] = One( v.X ); pixels[o + 1] = One( v.Y ); pixels[o + 2] = One( v.Z ); pixels[o + 3] = 255;
		}
		var shape = item.Shape;
		(Vector3 P, Vector3 N) At( int i ) => (item.Position + Vector3.Transform( shape.Vertices[i].P * item.Scale, item.Rotation ), Vector3.Transform( shape.Vertices[i].N, item.Rotation ));
		var reach = lights?.LightsAt( item.Origin ).Where( l => on.Contains( l.L.Style ) ).ToList() ?? [];
		if ( item.VertexLight is { } vhv && Matches( vhv, shape ) )
		{
			// switchable lights aren't in it: the engine adds those that are on
			var switched = reach.Where( l => l.L.Style != 0 ).Select( l => l.L ).ToArray();
			for ( var g = 0; g < shape.Groups.Count; g++ )
			{
				var (_, count, first) = shape.Groups[g];
				if ( first < 0 ) continue;
				var data = BitConverter.ToInt32( vhv, 40 + g * 28 + 8 );
				for ( var i = 0; i < count; i++ )
				{
					var o = data + i * 4;
					if ( switched.Length == 0 )
					{
						var to = (item.First - start + first + i) * 4;
						pixels[to] = vhv[o + 2]; pixels[to + 1] = vhv[o + 1]; pixels[to + 2] = vhv[o]; pixels[to + 3] = 255;
						continue;
					}
					static float Lin( byte b ) => MathF.Pow( b * 2 / 255f, 2.2f );
					var (p, n) = At( first + i );
					Store( first + i, switched.Aggregate( new Vector3( Lin( vhv[o + 2] ), Lin( vhv[o + 1] ), Lin( vhv[o] ) ), ( sum, l ) => sum + Shine( l, p, n, false ) ) );
				}
			}
			return true;
		}
		var cube = new Vector3[6];
		if ( ambient is not null && !ambient.Sample( item.Origin, cube, 0 ) ) ambient.Sample( world.OpenNear( item.Origin ), cube, 0 );
		var near = reach.OrderByDescending( l => MathF.Max( l.Color.X, MathF.Max( l.Color.Y, l.Color.Z ) ) ).ToList();
		// the four strongest light each vertex, the rest go into the ambient cube
		foreach ( var l in near.Skip( 4 ) ) ModelLighting.Add( cube, 0, l.Dir, l.Color );
		var strong = near.Take( 4 ).Select( l => l.L ).ToArray();
		for ( var i = 0; i < shape.Vertices.Length; i++ )
		{
			var (p, n) = At( i );
			var sq = n * n;
			var sum = cube[n.X >= 0 ? 0 : 3] * sq.X + cube[n.Y >= 0 ? 1 : 4] * sq.Y + cube[n.Z >= 0 ? 2 : 5] * sq.Z;
			foreach ( var l in strong ) sum += Shine( l, p, n, shape.Vertices[i].HalfLambert );
			Store( i, sum );
		}
		return false;
	}

	static Vector3 Shine( BspWorld.WorldLight l, Vector3 p, Vector3 n, bool halfLambert )
	{
		var (ratio, direction) = l.Type == 3 ? (1, -Vector3.Normalize( l.Normal )) : ModelLighting.Falloff( l, p );
		var cos = Vector3.Dot( n, direction );
		return l.Intensity * (ratio * (halfLambert ? (cos * 0.5f + 0.5f) * (cos * 0.5f + 0.5f) : MathF.Max( 0, cos )));
	}

	/// <summary>Whether a light file belongs to this model: the same groups of vertices in the same order.</summary>
	static bool Matches( byte[] vhv, Shape shape )
	{
		if ( vhv.Length < 40 || BitConverter.ToInt32( vhv, 12 ) != 4 || BitConverter.ToInt32( vhv, 20 ) != shape.Groups.Count || vhv.Length < 40 + shape.Groups.Count * 28 ) return false;
		for ( var g = 0; g < shape.Groups.Count; g++ )
		{
			var at = 40 + g * 28;
			if ( BitConverter.ToInt32( vhv, at ) != shape.Groups[g].Lod || BitConverter.ToInt32( vhv, at + 4 ) != shape.Groups[g].Count ) return false;
			var data = BitConverter.ToInt32( vhv, at + 8 );
			if ( data < 0 || data + (long)shape.Groups[g].Count * 4 > vhv.Length ) return false;
		}
		return true;
	}

	// ---- the files

	/// <summary>Writes everything, once all of the map has been asked for and the lights that are on are known.</summary>
	public void Finish( LeafAmbient? ambient, ModelLighting? lights, Action<string> log )
	{
		var lightmap = LightmapPixels();
		Write( "lightmap", lightmap );
		Corner( "switch_l", lightmap, atlasWidth, switchedBlock.W, switchedBlock.H );
		SwitchedLightmaps();
		Write( "vertexlight", VertexLightPixels( ambient, lights, out var vertexLightHeight, out var fromMap ) );
		for ( var i = 0; i < cubes.Count; i++ ) Write( $"cube_{i}", cubes[i].Data );
		long triangles = 0;
		var index = new StringBuilder();
		index.Append( $"1 {atlasWidth} {atlasHeight} {VertexLightWidth} {vertexLightHeight} {cubes.Count} {materialLines.Count} {meshes.Count} {switchLines.Count}\n" );
		foreach ( var c in cubes ) index.Append( $"{c.Size} {c.Mips}\n" );
		foreach ( var m in materialLines ) index.Append( m ).Append( '\n' );
		for ( var i = 0; i < meshes.Count; i++ )
		{
			var m = meshes[i];
			triangles += m.Indices.Length / 3;
			index.Append( $"{m.Vertices.Length} {m.Indices.Length} {N( m.Mins.X )} {N( m.Mins.Y )} {N( m.Mins.Z )} {N( m.Maxs.X )} {N( m.Maxs.Y )} {N( m.Maxs.Z )}" );
			foreach ( var p in m.Parts ) index.Append( $" {p.Material} {p.First} {p.Count}" );
			index.Append( '\n' );
			var bytes = new byte[m.Vertices.Length * Marshal.SizeOf<Vertex>() + m.Indices.Length * 4];
			MemoryMarshal.AsBytes( m.Vertices.AsSpan() ).CopyTo( bytes );
			MemoryMarshal.AsBytes( m.Indices.AsSpan() ).CopyTo( bytes.AsSpan( bytes.Length - m.Indices.Length * 4 ) );
			Write( $"mesh_{i}", bytes );
		}
		foreach ( var l in switchLines ) index.Append( l ).Append( '\n' );
		Write( "index", Encoding.UTF8.GetBytes( index.ToString() ) );
		foreach ( var old in Directory.GetFiles( Path.Combine( assets, folder ), "*.txt" ) )
			if ( !written.Contains( Path.GetFileNameWithoutExtension( old ) ) ) File.Delete( old );
		// the scene names this conversion, so an editor that has the last one open reads the data again
		var stamp = System.Convert.ToHexString( contents.GetCurrentHash() );
		foreach ( var c in components.Concat( switches ) ) c["Stamp"] = stamp;
		log( $"  GMod's own light: {atlas.Count} faces in a {atlasWidth}x{atlasHeight} lightmap, {vertexCount:n0} vertices of {lit.Count} props ({fromMap} with the light the map stores for them), {cubes.Count} cubemaps, {written.Count( f => f.StartsWith( 't' ) )} textures as they are in the game, {triangles:n0} triangles" );
	}

	readonly System.IO.Hashing.XxHash64 contents = new();

	void Write( string name, byte[] data )
	{
		contents.Append( Encoding.UTF8.GetBytes( name ) );
		contents.Append( data );
		written.Add( name );
		var path = Path.Combine( assets, folder, name + ".txt" );
		if ( File.Exists( path ) && new FileInfo( path ).Length == data.Length && File.ReadAllBytes( path ).AsSpan().SequenceEqual( data ) ) return;
		File.WriteAllBytes( path, data );
	}
}
