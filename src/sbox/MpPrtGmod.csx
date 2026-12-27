using System;
using System.Collections.Generic;

// Draws a converted map with the light GMod draws it with. MapPorter copies the light the map's compiler stored (the
// lightmaps of the world, the light on every vertex of a prop), its textures and its env_cubemaps out of the .bsp as they
// are; mapporter_gmod.shader puts them together the way the Source engine does. Nothing is baked in s&box.
// A script file (.csx) in plain C#: everything big is read in one go, never a vertex or a pixel at a time.

/// <summary>One map's data, read once and shared by everything that draws from it.</summary>
public sealed class MpPrtGmodData
{
	static readonly Dictionary<string, MpPrtGmodData> Loaded = new Dictionary<string, MpPrtGmodData>();

	string folder;
	string[] materialLines;
	string[] meshLines;
	Material[] materials;
	Model[] models;
	Texture[] cubes;
	string[] cubeLines;
	Texture lightmap;
	Texture vertexLight;
	Texture white;
	Texture flat;
	Texture noCube;
	// a place in the lightmap or the vertex light for every few lights the map can turn off together: "l y w h styles"
	string[] switchLines;
	int[] switchStates;
	readonly Dictionary<string, byte[]> switchFiles = new Dictionary<string, byte[]>();
	readonly HashSet<int> stylesOff = new HashSet<int>();
	readonly Dictionary<string, Texture> textures = new Dictionary<string, Texture>();

	/// <summary>The map's data, read again when the map was converted again (its stamp changed).</summary>
	public static MpPrtGmodData Of( string folder, string stamp )
	{
		string key = folder + "|" + stamp;
		MpPrtGmodData data;
		if ( Loaded.TryGetValue( key, out data ) ) return data;
		// one map at a time is drawn: let go of an older conversion of this one
		List<string> old = new List<string>();
		foreach ( string k in Loaded.Keys ) if ( k.StartsWith( folder + "|" ) ) old.Add( k );
		foreach ( string k in old ) Loaded.Remove( k );
		data = new MpPrtGmodData();
		data.folder = folder;
		if ( !data.Read() ) data = null;
		Loaded[key] = data;
		return data;
	}

	bool Read()
	{
		if ( !FileSystem.Mounted.FileExists( folder + "/index.txt" ) )
		{
			Log.Warning( "MapPorter: " + folder + " is missing, convert the map again" );
			return false;
		}
		string[] lines = FileSystem.Mounted.ReadAllText( folder + "/index.txt" ).Split( '\n' );
		// lightmap width and height, vertex light width and height, how many cubes, materials and meshes; then a line for each
		string[] head = lines[0].Split( ' ' );
		int lightW = head[1].ToInt(), lightH = head[2].ToInt(), vertW = head[3].ToInt(), vertH = head[4].ToInt();
		int cubeCount = head[5].ToInt();
		int materialCount = head[6].ToInt(), meshCount = head[7].ToInt();
		cubeLines = new string[cubeCount];
		for ( int i = 0; i < cubeCount; i++ ) cubeLines[i] = lines[1 + i];

		materialLines = new string[materialCount];
		for ( int i = 0; i < materialCount; i++ ) materialLines[i] = lines[1 + cubeCount + i];
		materials = new Material[materialCount];
		meshLines = new string[meshCount];
		for ( int i = 0; i < meshCount; i++ ) meshLines[i] = lines[1 + cubeCount + materialCount + i];
		models = new Model[meshCount];
		int switchCount = head.Length > 8 ? head[8].ToInt() : 0;
		switchLines = new string[switchCount];
		switchStates = new int[switchCount];
		for ( int i = 0; i < switchCount; i++ )
		{
			switchLines[i] = lines[1 + cubeCount + materialCount + meshCount + i];
			switchStates[i] = (1 << switchLines[i].Split( ' ' )[4].Split( ',' ).Length) - 1;
		}

		lightmap = Texture.Create( lightW, lightH, ImageFormat.RGBA8888 ).WithData( FileSystem.Mounted.ReadAllBytes( folder + "/lightmap.txt" ).ToArray() ).Finish();
		vertexLight = Texture.Create( vertW, vertH, ImageFormat.RGBA8888 ).WithData( FileSystem.Mounted.ReadAllBytes( folder + "/vertexlight.txt" ).ToArray() ).Finish();
		cubes = new Texture[cubeCount];

		white = Texture.Create( 1, 1, ImageFormat.RGBA8888 ).WithData( new byte[] { 255, 255, 255, 255 } ).Finish();
		flat = Texture.Create( 1, 1, ImageFormat.RGBA8888 ).WithData( new byte[] { 128, 128, 255, 255 } ).Finish();
		noCube = Texture.CreateCube( 1, 1, ImageFormat.RGBA8888 ).WithData( new byte[24] ).Finish();
		return true;
	}

	/// <summary>Turns a light of the map on or off, by its light style: the places it reaches get the light the engine
	/// would add up for them, which MapPorter worked out for every combination.</summary>
	public void Switch( int style, bool on )
	{
		if ( on ? !stylesOff.Remove( style ) : !stylesOff.Add( style ) ) return;
		bool world = false, props = false;
		for ( int i = 0; i < switchLines.Length; i++ )
		{
			string[] p = switchLines[i].Split( ' ' );
			string[] styles = p[4].Split( ',' );
			int state = 0;
			for ( int s = 0; s < styles.Length; s++ ) if ( !stylesOff.Contains( styles[s].ToInt() ) ) state |= 1 << s;
			if ( state == switchStates[i] ) continue;
			switchStates[i] = state;
			// a .tga picture of the part that switches, with these rows' new light copied in
			byte[] whole = SwitchFile( p[0] ), part = SwitchFile( i + "_" + state );
			Array.Copy( part, 0, whole, 18 + p[1].ToInt() * p[2].ToInt() * 3, part.Length );
			if ( p[0] == "l" ) world = true; else props = true;
		}
		if ( world ) Upload( lightmap, SwitchFile( "l" ) );
		if ( props ) Upload( vertexLight, SwitchFile( "v" ) );
	}

	/// <summary>Reads what the switch of a light needs while the map loads, so that nothing is read when it is used.</summary>
	public void Prepare( int style )
	{
		for ( int i = 0; i < switchLines.Length; i++ )
		{
			string[] p = switchLines[i].Split( ' ' );
			string[] styles = p[4].Split( ',' );
			if ( Array.IndexOf( styles, style.ToString() ) < 0 ) continue;
			SwitchFile( p[0] );
			for ( int s = 0; s < 1 << styles.Length; s++ ) SwitchFile( i + "_" + s );
		}
	}

	byte[] SwitchFile( string name )
	{
		byte[] bytes;
		if ( switchFiles.TryGetValue( name, out bytes ) ) return bytes;
		bytes = FileSystem.Mounted.ReadAllBytes( folder + "/switch_" + name + ".txt" ).ToArray();
		switchFiles[name] = bytes;
		return bytes;
	}

	/// <summary>Replaces the top left corner of a texture, the only part a script can reach.</summary>
	static void Upload( Texture texture, byte[] tga )
	{
		Bitmap picture = Bitmap.CreateFromBytes( tga );
		texture.Update( picture );
		picture.Dispose();
	}

	Texture TextureOf( string name, Texture none )
	{
		if ( name == "-" ) return none;
		Texture t;
		if ( textures.TryGetValue( name, out t ) ) return t;
		// format_width_height_mips in the file's name; its pixels are the game's own, mips and all (only a static texture keeps those)
		string[] p = name.Split( '_' );
		ImageFormat format = p[1] == "dxt1" ? ImageFormat.DXT1_ONEBITALPHA : p[1] == "dxt3" ? ImageFormat.DXT3 : p[1] == "dxt5" ? ImageFormat.DXT5 : ImageFormat.RGBA8888;
		t = Texture.Create( p[2].ToInt(), p[3].ToInt(), format ).WithStaticUsage().WithMips( p[4].ToInt() ).WithData( FileSystem.Mounted.ReadAllBytes( folder + "/" + name + ".txt" ).ToArray() ).Finish();
		if ( t == null ) t = none;
		textures[name] = t;
		return t;
	}

	public Texture CubeOf( int index )
	{
		if ( index < 0 || index >= cubes.Length ) return noCube;
		if ( cubes[index] == null )
		{
			string[] p = cubeLines[index].Split( ' ' );
			cubes[index] = Texture.CreateCube( p[0].ToInt(), p[0].ToInt(), ImageFormat.RGBA8888 ).WithStaticUsage().WithMips( p[1].ToInt() ).WithData( FileSystem.Mounted.ReadAllBytes( folder + "/cube_" + index + ".txt" ).ToArray() ).Finish();
		}
		return cubes[index];
	}

	public Texture VertexLight { get { return vertexLight; } }

	Material MaterialOf( int index )
	{
		if ( materials[index] != null ) return materials[index];
		string[] p = materialLines[index].Split( ' ' );
		Material m;
		// one of s&box's own materials, for what isn't drawn this way (water, refraction)
		if ( p[0] == "vmat" ) m = Material.Load( p[1] );
		else
		{
			m = Material.Create( "mapporter_gmod_" + index, "shaders/mapporter/mapporter_gmod.shader" );
			m.Set( "Lightmap", lightmap );
			m.Set( "Base", white );
			m.Set( "Base2", white );
			m.Set( "Detail", white );
			m.Set( "EnvMask", white );
			m.Set( "SelfIllumMask", white );
			m.Set( "Bump", flat );
			m.Set( "Env", noCube );
			m.Set( "Tint", new Vector3( 1, 1, 1 ) );
			m.Set( "SelfIllumTint", new Vector3( 1, 1, 1 ) );
			m.Set( "EnvTint", new Vector3( 0, 0, 0 ) );
			m.Set( "DetailScale", 4f );
			m.Set( "EnvSaturation", 1f );
			m.Set( "Fresnel", 1f );
			m.Set( "Alpha", 1f );
			m.Set( "AlphaCutoff", 0.5f );
			m.Set( "Fogged", 1f );
			for ( int i = 1; i < p.Length; i++ )
			{
				int eq = p[i].IndexOf( '=' );
				if ( eq < 0 ) continue;
				string name = p[i].Substring( 0, eq ), value = p[i].Substring( eq + 1 );
				if ( name.StartsWith( "Mirror" ) ) continue; // drawn over it by MpPrtMirrors
				if ( name.StartsWith( "F_" ) ) m.SetFeature( name, value.ToInt() );
				else if ( name == "Env" ) m.Set( name, CubeOf( value.ToInt() ) );
				else if ( name == "Bump" ) m.Set( name, TextureOf( value, flat ) );
				else if ( name == "Base" || name == "Base2" || name == "Detail" || name == "EnvMask" || name == "SelfIllumMask" ) m.Set( name, TextureOf( value, white ) );
				else if ( value.Contains( ',' ) )
				{
					string[] v = value.Split( ',' );
					m.Set( name, new Vector3( v[0].ToFloat(), v[1].ToFloat(), v[2].ToFloat() ) );
				}
				else m.Set( name, value.ToFloat() );
			}
		}
		materials[index] = m;
		return m;
	}

	/// <summary>A script can't read an array of structs from a file, but s&box's own serializer can: this puts the header it
	/// writes for a one element array (kind, count, type) before the file's bytes.</summary>
	static byte[] Packed( byte[] one, int elementSize, int count, byte[] file, int at, int size )
	{
		int header = one.Length - elementSize;
		byte[] all = new byte[header + size];
		Array.Copy( one, 0, all, 0, header );
		all[1] = (byte)(count & 255);
		all[2] = (byte)((count >> 8) & 255);
		all[3] = (byte)((count >> 16) & 255);
		all[4] = (byte)((count >> 24) & 255);
		Array.Copy( file, at, all, header, size );
		return all;
	}

	/// <summary>What a mesh is made of, read from its file.</summary>
	void Geometry( int index, string[] p, out Vertex[] vertices, out int[] indices )
	{
		int vertexCount = p[0].ToInt(), indexCount = p[1].ToInt();
		byte[] file = FileSystem.Mounted.ReadAllBytes( folder + "/mesh_" + index + ".txt" ).ToArray();
		int vertexBytes = file.Length - indexCount * 4;
		vertices = TypeLibrary.FromBytes<Vertex[]>( Packed( TypeLibrary.ToBytes( new Vertex[1] ), vertexBytes / vertexCount, vertexCount, file, 0, vertexBytes ) );
		indices = TypeLibrary.FromBytes<int[]>( Packed( TypeLibrary.ToBytes( new int[1] ), 4, indexCount, file, vertexBytes, indexCount * 4 ) );
	}

	/// <summary>Adds the mirrors in a mesh, standing at a place: its triangles whose material has one.</summary>
	public void MirrorsOf( int index, Transform place, List<MpPrtMirror> mirrors )
	{
		if ( index < 0 || index >= meshLines.Length ) return;
		string[] p = meshLines[index].Split( ' ' );
		Vertex[] vertices = null;
		int[] indices = null;
		for ( int part = 8; part + 2 < p.Length; part += 3 )
		{
			string line = materialLines[p[part].ToInt()];
			if ( !line.Contains( " Mirror=1" ) ) continue;
			if ( vertices == null ) Geometry( index, p, out vertices, out indices );
			int first = p[part + 1].ToInt(), stop = first + p[part + 2].ToInt();
			for ( int i = first; i + 2 < stop; i += 3 )
			{
				Vector3 at = place.PointToWorld( vertices[indices[i]].Position );
				Vector3 normal = (place.Rotation * vertices[indices[i]].Normal).Normal;
				MpPrtMirror mirror = null;
				foreach ( MpPrtMirror m in mirrors ) if ( m.Line == line && Vector3.Dot( m.Normal, normal ) > 0.9999f && MathF.Abs( Vector3.Dot( at - m.Position, normal ) ) < 1 ) { mirror = m; break; }
				if ( mirror == null )
				{
					mirror = new MpPrtMirror();
					mirror.Line = line;
					mirror.Position = at;
					mirror.Normal = normal;
					mirror.Bounds = new BBox( at, at );
					mirror.Bump = flat;
					mirror.Mask = white;
					foreach ( string field in line.Split( ' ' ) )
					{
						int eq = field.IndexOf( '=' );
						if ( eq < 0 ) continue;
						string name = field.Substring( 0, eq ), value = field.Substring( eq + 1 );
						string[] v = value.Split( ',' );
						if ( name == "MirrorBump" ) mirror.Bump = TextureOf( value, flat );
						else if ( name == "MirrorMask" ) mirror.Mask = TextureOf( value, white );
						else if ( name == "MirrorAmount" ) mirror.Amount = value.ToFloat();
						else if ( name == "MirrorTint" ) mirror.Tint = new Vector3( v[0].ToFloat(), v[1].ToFloat(), v[2].ToFloat() );
						else if ( name == "MirrorFresnel" ) mirror.Fresnel = new Vector3( v[0].ToFloat(), v[1].ToFloat(), v[2].ToFloat() );
					}
					mirrors.Add( mirror );
				}
				for ( int c = 0; c < 3; c++ )
				{
					Vertex x = vertices[indices[i + c]];
					x.Position = place.PointToWorld( x.Position );
					x.Normal = normal;
					Vector3 t = place.Rotation * new Vector3( x.Tangent.x, x.Tangent.y, x.Tangent.z );
					x.Tangent = new Vector4( t.x, t.y, t.z, x.Tangent.w );
					mirror.Vertices.Add( x );
					mirror.Bounds = mirror.Bounds.AddPoint( x.Position );
				}
			}
		}
	}

	public Model ModelOf( int index )
	{
		if ( index < 0 || index >= models.Length ) return null;
		if ( models[index] != null ) return models[index];
		// vertices, indices, the corners of its box, then for each material its number, first index and how many
		string[] p = meshLines[index].Split( ' ' );
		Vertex[] vertices;
		int[] indices;
		Geometry( index, p, out vertices, out indices );
		Mesh mesh = new Mesh( MaterialOf( p[8].ToInt() ) );
		mesh.CreateVertexBuffer<Vertex>( vertices.Length, new List<Vertex>( vertices ) );
		mesh.CreateIndexBuffer( indices.Length, new List<int>( indices ) );
		mesh.Bounds = new BBox( new Vector3( p[2].ToFloat(), p[3].ToFloat(), p[4].ToFloat() ), new Vector3( p[5].ToFloat(), p[6].ToFloat(), p[7].ToFloat() ) );
		mesh.SetIndexRange( p[9].ToInt(), p[10].ToInt() );
		for ( int i = 11; i + 2 < p.Length; i += 3 ) mesh.AddSubMesh( MaterialOf( p[i].ToInt() ), p[i + 1].ToInt(), p[i + 2].ToInt() );
		ModelBuilder builder = Model.Builder;
		builder.AddMesh( mesh );
		models[index] = builder.Create();
		return models[index];
	}
}

/// <summary>The mirror surfaces of a map that lie in one plane and share a material.</summary>
public sealed class MpPrtMirror
{
	public string Line;
	public Vector3 Position;
	public Vector3 Normal;
	public BBox Bounds;
	public Texture Bump;
	public Texture Mask;
	public float Amount;
	public Vector3 Tint;
	/// <summary>Added at a glance, the power it grows with, seen head on.</summary>
	public Vector3 Fresnel;
	public readonly List<Vertex> Vertices = new List<Vertex>();
	public GpuBuffer<Vertex> Buffer;
}

/// <summary>Gives the ModelRenderer beside it a piece of the map to draw, with its light.</summary>
public sealed class MpPrtGmod : Component, Component.ExecuteInEditor
{
	/// <summary>The folder of the map's data.</summary>
	[Property] public string Folder { get; set; } = "";
	/// <summary>Changes with every conversion, so that the editor reads the data again.</summary>
	[Property] public string Stamp { get; set; } = "";
	/// <summary>Which mesh to draw.</summary>
	[Property] public int Mesh { get; set; } = -1;
	/// <summary>Props: where the light of its vertices starts.</summary>
	[Property] public int Light { get; set; }
	/// <summary>Props: the env_cubemap it reflects, -1 for none.</summary>
	[Property] public int Cube { get; set; } = -1;

	protected override void OnAwake() { Apply(); }

	protected override void OnEnabled() { Apply(); }

	void Apply()
	{
		ModelRenderer r = GameObject.Components.Get<ModelRenderer>( FindMode.EverythingInSelf );
		if ( r == null || Mesh < 0 ) return;
		MpPrtGmodData data = MpPrtGmodData.Of( Folder, Stamp );
		if ( data == null ) return;
		r.Model = data.ModelOf( Mesh );
		r.Attributes.Set( "GmodVertexLight", data.VertexLight );
		r.Attributes.Set( "GmodLightBase", (float)Light );
		r.Attributes.Set( "GmodEnv", data.CubeOf( Cube ) );
	}
}
